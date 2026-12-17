using System.Text.Json.Serialization;
using BrimDeck.Protocol;

namespace BrimDeck.Core.Agents;

// What a coding agent's session is doing, as its hooks report it (NoticeMessage of type "agent").
public enum AgentState { Started, Working, Approval, Question, Done, Idle, Ended }

// One session of a coding agent. Harness is the tool's id (AgentHarnessIds), Name the name it is shown by; Project the folder
// it works in (its last part); Prompt what it was last asked; Message what it said last. Since: when its current task began,
// the start of the working turn (a wait for the user within it does not start it again); the collapsed row counts from it.
public sealed record AgentSession(string Harness, string Name, string Id, AgentState State, string Project, string Prompt, string Message,
    DateTimeOffset StartedAt, DateTimeOffset UpdatedAt)
{
    [JsonIgnore] public string Key => Harness + "\u0001" + Id;
    public DateTimeOffset Since { get; init; } = UpdatedAt;
    // While it waits for the user: the mark of the tool call it waits on (NoticeMessage.Call), when its hook gave one.
    public string? Call { get; init; }
    // The file the tool writes the session to, when its hook names one (AgentTranscripts).
    public string? Transcript { get; init; }
    // The session's name in its tool, read from the tool's own files (AgentTitles); null when none was read.
    public string? Title { get; init; }
    // The icon its reports gave it (brim agent report --icon): BrimDeck's copy of the picture ("agent-icon:<name>", which
    // AgentCenter puts in the report's Icon in place of the file), null for none. A report without an icon keeps it; one that
    // asks for none (HideIcon) takes it away.
    public string? Icon { get; init; }
    // The first prompt BrimDeck saw, which names the session when its tool gives no name.
    public string FirstPrompt { get; init; } = "";
    // Its turns as BrimDeck saw them, the oldest first, the newest last (at most AgentSessions.TurnLimit).
    public IReadOnlyList<AgentTurn> Turns { get; init; } = [];

    // What the notices page calls the session: its name in its tool, else its first prompt, else its folder, else its tool.
    [JsonIgnore] public string Shown => Title is { Length: > 0 } title ? title : FirstPrompt.Length > 0 ? FirstPrompt : Project.Length > 0 ? Project : Name;
}

// How a turn ended: it still runs (or waits for the user), it finished, the user stopped it, or the session fell silent with no
// word of how it ended (a terminal closed, BrimDeck not running then).
public enum AgentTurnEnd { Running, Done, Stopped, Unknown }

// One turn of a session: the prompt that started it, when it started and ended, how, and the last thing the agent said in it.
public sealed record AgentTurn(string Prompt, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, AgentTurnEnd End, string Reply);

// The sessions BrimDeck knows of, with their turns. They are kept with the recent notices (NoticeHistory, for as long as the
// notices are), so that a restart brings them back (Restore). A session that works but reports nothing for a while counts as
// idle: a terminal closed without its session ending says nothing more.
public sealed class AgentSessions
{
    // How long a finished turn shows, on the collapsed row and on the notices page, before the session counts as idle.
    public static readonly TimeSpan DoneFor = TimeSpan.FromMinutes(10);
    // How long a working session may be silent before it counts as idle (a long tool run says nothing between hooks).
    public static readonly TimeSpan WorkingSilence = TimeSpan.FromMinutes(30);
    // How long a silent session counts as idle; after that it is history (AgentState.Ended): still one row, listed last, in
    // none of the states counted. It leaves, with its notices, once the recent notices are no longer kept that long (Age's keep).
    public static readonly TimeSpan RecordAfter = TimeSpan.FromHours(24);
    // Turns kept of each session; the oldest go first. Sessions have no limit: one leaves when it ends or is silent too long.
    public const int TurnLimit = 20;

    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);

    // In the order the collapsed row and the panel show them: those waiting for the user first, then working, then finished,
    // and within each the most recent first.
    public IReadOnlyList<AgentSession> All => [.. _sessions.Values.OrderBy(s => Rank(s.State)).ThenByDescending(s => s.UpdatedAt)];

    // The sessions worth showing on the collapsed row: waiting for the user, working, or finished a short while ago.
    public IReadOnlyList<AgentSession> Active(DateTimeOffset now) => [.. All.Where(s => s.State is AgentState.Approval or AgentState.Question or AgentState.Working
        || s.State == AgentState.Done && now - s.UpdatedAt < DoneFor)];

    public static int Rank(AgentState state) => state switch
    {
        AgentState.Approval or AgentState.Question => 0, AgentState.Working => 1, AgentState.Done => 2, AgentState.Started or AgentState.Idle => 3, _ => 4
    };

    public static AgentState? Parse(string? state) => state switch
    {
        AgentSessionStates.Started => AgentState.Started, AgentSessionStates.Working => AgentState.Working, AgentSessionStates.Approval => AgentState.Approval,
        AgentSessionStates.Question => AgentState.Question, AgentSessionStates.Done => AgentState.Done, AgentSessionStates.Idle => AgentState.Idle,
        AgentSessionStates.Ended => AgentState.Ended, _ => null
    };

    public int Count => _sessions.Count;
    public AgentSession? Find(string key) => _sessions.GetValueOrDefault(key);
    public AgentSession? Find(string harness, string id) => Find(harness + "\u0001" + id);

    // Takes one report (validated: NoticeProtocol.Validate). True when what is shown changed.
    public bool Apply(NoticeMessage message, DateTimeOffset now)
    {
        if (message.Type != NoticeTypes.Agent || Parse(message.State) is not { } state || string.IsNullOrWhiteSpace(message.AppId) || string.IsNullOrWhiteSpace(message.Session)) return false;
        string harness = message.AppId.Trim(), id = message.Session.Trim(), key = harness + "\u0001" + id;
        _sessions.TryGetValue(key, out var before);
        // The session ended: it stays, one row with its turns and notices, as idle (a turn it just finished shows for its time);
        // a day later it is history (Age). One not known is not added.
        if (state == AgentState.Ended)
        {
            if (before is null || before.State == AgentState.Ended) return false;
            state = AgentState.Idle;
        }
        string Text(string? text, string kept) => string.IsNullOrWhiteSpace(text) ? kept : NoticeProtocol.Clean(text, singleLine: true).Trim();
        string? icon = message.HideIcon == true ? null : string.IsNullOrWhiteSpace(message.Icon) ? before?.Icon : message.Icon.Trim();
        // A new prompt starts the words over; a later report keeps what it does not say.
        bool fresh = state == AgentState.Working && message.Title is { Length: > 0 };
        // The result of another tool call than the one the session waits on (one run beside it, a subagent's, which shares the
        // session's id) does not end the wait: the session is alive, and still waits.
        if (!fresh && state == AgentState.Working && before is { State: AgentState.Approval or AgentState.Question, Call: { Length: > 0 } pending }
            && message.Call is { Length: > 0 } call && call != pending)
        {
            _sessions[key] = before with { UpdatedAt = now, Icon = icon };
            return before.Icon != icon;
        }
        // A session BrimDeck already knows that says it started goes on as it was: WorkBuddy says so right after each prompt,
        // Qoder when a task is opened again, Claude Code when it compacts in the middle of a turn. A record that starts again is
        // a session again.
        if (state == AgentState.Started && before is not null && before.State != AgentState.Ended)
        {
            if (before.State is AgentState.Working or AgentState.Approval or AgentState.Question) _sessions[key] = before with { UpdatedAt = now };
            return Iconed(harness, id, icon);
        }
        // A tool that says it is idle right after its turn finished (Claude Code's and Qoder's idle_prompt) leaves the finished
        // turn showing for its time.
        if (state == AgentState.Idle && before?.State == AgentState.Done) return Iconed(harness, id, icon);
        var session = new AgentSession(harness, Text(message.AppName, before?.Name ?? harness), id, state,
            Text(message.Context, before?.Project ?? ""), Text(message.Title, before?.Prompt ?? ""), fresh ? Text(message.Body, "") : Text(message.Body, before?.Message ?? ""),
            before?.StartedAt ?? now, now)
        {
            // A turn starts with a new prompt, or with work that follows anything but working or waiting for the user.
            Since = before is not null && !fresh && (state is AgentState.Approval or AgentState.Question
                || before.State is AgentState.Working or AgentState.Approval or AgentState.Question) ? before.Since : now,
            Call = state is AgentState.Approval or AgentState.Question && !string.IsNullOrWhiteSpace(message.Call) ? message.Call : null,
            Transcript = string.IsNullOrWhiteSpace(message.Transcript) ? before?.Transcript : message.Transcript,
            Title = before?.Title,
            Icon = icon,
            FirstPrompt = before?.FirstPrompt is { Length: > 0 } first ? first : fresh ? Text(message.Title, "") : ""
        };
        session = session with { Turns = Turned(before, session, state, fresh, now) };
        _sessions[key] = session;
        return before is null || before with { UpdatedAt = now } != session;
    }

    // The session's turns after a report. A new prompt starts a turn (one still open ends with it); work or a wait for the user
    // with no turn open starts one with the last prompt known (BrimDeck started in the middle of a turn, or the tool tells no
    // prompt); a finished turn ends the open one with the last thing said, or adds it whole when none was open; a report that
    // the user stopped the turn ends it as stopped. The list is the one before when nothing changed, so that the session compares equal.
    private static IReadOnlyList<AgentTurn> Turned(AgentSession? before, AgentSession session, AgentState state, bool fresh, DateTimeOffset now)
    {
        var turns = before?.Turns ?? [];
        var open = turns.Count > 0 && turns[^1].End == AgentTurnEnd.Running ? turns[^1] : null;
        List<AgentTurn>? next = null;
        void Close(AgentTurnEnd end, string reply) { next ??= [.. turns]; next[^1] = open! with { EndedAt = now, End = end, Reply = reply }; open = null; }
        void Open(string prompt, DateTimeOffset at) { next ??= [.. turns]; next.Add(open = new AgentTurn(prompt, at, null, AgentTurnEnd.Running, "")); }
        if (fresh)
        {
            if (open is not null) Close(AgentTurnEnd.Done, open.Reply);
            Open(session.Prompt, now);
        }
        else if (state is AgentState.Working or AgentState.Approval or AgentState.Question)
        {
            if (open is null) Open(session.Prompt, session.Since);
        }
        else if (state == AgentState.Done)
        {
            if (open is null) Open(session.Prompt, before?.Since ?? now);
            Close(AgentTurnEnd.Done, session.Message);
        }
        else if (state == AgentState.Idle && open is not null) Close(AgentTurnEnd.Stopped, before?.Message ?? "");
        if (next is null) return turns;
        if (next.Count > TurnLimit) next.RemoveRange(0, next.Count - TurnLimit);
        return next;
    }

    // The session's name in its tool (AgentTitles). True when it changed.
    public bool Titled(string harness, string id, string? title)
    {
        string key = harness + "\u0001" + id;
        title = string.IsNullOrWhiteSpace(title) ? null : NoticeProtocol.Clean(title, singleLine: true).Trim();
        if (!_sessions.TryGetValue(key, out var session) || session.Title == title || title is null) return false;
        _sessions[key] = session with { Title = title };
        return true;
    }

    // The session's icon (AgentSession.Icon), once BrimDeck made its copy of the picture a report named. True when it changed.
    public bool Iconed(string harness, string id, string? icon)
    {
        string key = harness + "\u0001" + id;
        if (!_sessions.TryGetValue(key, out var session) || session.Icon == icon) return false;
        _sessions[key] = session with { Icon = icon };
        return true;
    }

    // The icon the tool's sessions were given last (AgentSession.Icon), for where the tool shows apart from any session; null
    // when none of them has one.
    public string? LastIcon(string harness)
        => _sessions.Values.Where(s => s.Harness == harness && s.Icon is not null).OrderByDescending(s => s.UpdatedAt).FirstOrDefault()?.Icon;

    // The prompt of the session's last turn, read from its transcript when no hook told it (the turn began before BrimDeck saw the
    // session, AgentTitles.LastPrompt): it fills the turn's prompt and the session's where they are empty. True when it changed.
    public bool Prompted(string harness, string id, string? prompt)
    {
        string key = harness + "\u0001" + id;
        prompt = string.IsNullOrWhiteSpace(prompt) ? null : NoticeProtocol.Clean(prompt, singleLine: true).Trim();
        if (prompt is null || !_sessions.TryGetValue(key, out var session) || session.Turns.Count == 0 || session.Turns[^1].Prompt.Length > 0) return false;
        if (prompt.Length > 200) prompt = prompt[..199] + "…";
        var turns = session.Turns.Take(session.Turns.Count - 1).Append(session.Turns[^1] with { Prompt = prompt }).ToList();
        _sessions[key] = session with
        {
            Turns = turns, Prompt = session.Prompt.Length > 0 ? session.Prompt : prompt, FirstPrompt = session.FirstPrompt.Length > 0 ? session.FirstPrompt : prompt
        };
        return true;
    }

    // Takes a session off the list (the notices page's delete); its next report brings it back.
    public bool Forget(string harness, string id) => _sessions.Remove(harness + "\u0001" + id);

    // A session whose waiting was answered, on the island or (its hook gone) in the tool: it works again until its next report
    // says otherwise.
    public bool Answered(string harness, string id, DateTimeOffset now)
    {
        string key = harness + "\u0001" + id;
        if (!_sessions.TryGetValue(key, out var session) || session.State is not (AgentState.Approval or AgentState.Question)) return false;
        _sessions[key] = session with { State = AgentState.Working, UpdatedAt = now, Call = null };
        return true;
    }

    // A session whose turn the user stopped, as its transcript tells (no hook does): it is idle.
    public bool Interrupted(string harness, string id, DateTimeOffset now)
    {
        string key = harness + "\u0001" + id;
        if (!_sessions.TryGetValue(key, out var session) || session.State is not (AgentState.Working or AgentState.Approval or AgentState.Question)) return false;
        var turns = session.Turns;
        if (turns.Count > 0 && turns[^1].End == AgentTurnEnd.Running)
            turns = [.. turns.Take(turns.Count - 1), turns[^1] with { EndedAt = now, End = AgentTurnEnd.Stopped, Reply = session.Message }];
        _sessions[key] = session with { State = AgentState.Idle, UpdatedAt = now, Call = null, Turns = turns };
        return true;
    }

    // Drops the sessions silent for longer than keep (the time the recent notices are kept), turns a working session that fell
    // silent idle (its turn ending unknown), and a finished one idle after a while. True when anything changed.
    public bool Age(DateTimeOffset now, TimeSpan keep)
    {
        bool changed = false;
        foreach (var session in _sessions.Values.ToList())
        {
            var silent = now - session.UpdatedAt;
            if (silent > keep) { Drop(session.Key); changed = true; }
            else if (session.State is AgentState.Working or AgentState.Approval or AgentState.Question && silent > WorkingSilence)
            {
                _sessions[session.Key] = Quieted(session);
                changed = true;
            }
            else if (session.State == AgentState.Done && silent >= DoneFor) { _sessions[session.Key] = session with { State = AgentState.Idle }; changed = true; }
            else if (session.State is AgentState.Idle or AgentState.Started && silent > RecordAfter) { _sessions[session.Key] = session with { State = AgentState.Ended }; changed = true; }
        }
        return changed;
    }

    // A session that no longer reports: idle, its open turn ended where it last reported, how unknown.
    private static AgentSession Quieted(AgentSession session)
    {
        var turns = session.Turns;
        if (turns.Count > 0 && turns[^1].End == AgentTurnEnd.Running)
            turns = [.. turns.Take(turns.Count - 1), turns[^1] with { EndedAt = session.UpdatedAt, End = AgentTurnEnd.Unknown, Reply = session.Message }];
        return session with { State = AgentState.Idle, Call = null, Turns = turns };
    }

    // The sessions kept from before BrimDeck restarted (NoticeHistory), those silent for longer than keep left out. A session that
    // reported meanwhile keeps what it reported, with the earlier turns put before its own. One that was working or waiting
    // goes on as working (its hook that waited for an answer here is gone, so the tool asks in its own window) until it reports
    // again or falls silent (Age). True when anything was added.
    public bool Restore(IEnumerable<AgentSession> kept, DateTimeOffset now, TimeSpan keep)
    {
        bool changed = false;
        foreach (var saved in kept)
        {
            if (string.IsNullOrEmpty(saved.Harness) || string.IsNullOrEmpty(saved.Id) || now - saved.UpdatedAt > keep) continue;
            var turns = saved.Turns ?? [];
            if (_sessions.TryGetValue(saved.Key, out var live))
            {
                var first = live.Turns.Count > 0 ? live.Turns[0].StartedAt : live.StartedAt;
                List<AgentTurn> earlier = [.. turns.Where(t => t.StartedAt < first && t.End != AgentTurnEnd.Running)];
                if (earlier.Count == 0 && live.Title is not null && (live.Icon is not null || saved.Icon is null)) continue;
                List<AgentTurn> merged = [.. earlier, .. live.Turns];
                if (merged.Count > TurnLimit) merged.RemoveRange(0, merged.Count - TurnLimit);
                _sessions[saved.Key] = live with
                {
                    Turns = merged, StartedAt = saved.StartedAt < live.StartedAt ? saved.StartedAt : live.StartedAt, Title = live.Title ?? saved.Title, Icon = live.Icon ?? saved.Icon,
                    FirstPrompt = !string.IsNullOrEmpty(saved.FirstPrompt) ? saved.FirstPrompt : live.FirstPrompt
                };
                changed = true;
                continue;
            }
            var session = saved with { Turns = turns, Call = null, FirstPrompt = saved.FirstPrompt ?? "", Prompt = saved.Prompt ?? "", Message = saved.Message ?? "", Project = saved.Project ?? "" };
            if (session.State is AgentState.Approval or AgentState.Question) session = session with { State = AgentState.Working };
            _sessions[saved.Key] = session;
            changed = true;
        }
        return changed;
    }

    public void Clear() => _sessions.Clear();

    // The notice history was cleared: every session but those working or waiting for the user goes too. True when any went.
    public bool ClearRecords()
    {
        var gone = _sessions.Values.Where(s => s.State is not (AgentState.Working or AgentState.Approval or AgentState.Question)).Select(s => s.Key).ToList();
        foreach (var key in gone) _sessions.Remove(key);
        return gone.Count > 0;
    }

    // The sessions that left the list since the last call (silent for longer than the notices are kept), not those the page
    // deleted (Forget): their notices go with them (AgentCenter), so a session never shows as loose notices of its moments.
    public IReadOnlyList<AgentSession> TakeDropped()
    {
        if (_dropped.Count == 0) return [];
        var dropped = _dropped.ToList();
        _dropped.Clear();
        return dropped;
    }

    private readonly List<AgentSession> _dropped = [];

    private bool Drop(string key)
    {
        if (!_sessions.Remove(key, out var session)) return false;
        _dropped.Add(session);
        return true;
    }
}

// The key (NoticeMessage.ReplaceId) of the notice an agent's hook sends for an approval or a question, so that BrimDeck knows
// which session an answer on the island belongs to: "agent:<harness>:<session>". One session asks one thing at a time.
public static class AgentKeys
{
    private const string Prefix = "agent:", DonePrefix = "agent-done:", StartPrefix = "agent-start:";

    public static string For(string harness, string session) => BrimDeck.Protocol.AgentKeysWire.For(harness, session);

    // The key of the notice BrimDeck itself posts when a session starts (AgentCenter): "agent-start:<harness>:<session>".
    public static string Start(string harness, string session) => StartPrefix + harness + ":" + session;

    public static (string Harness, string Session)? Ask(string? replaceKey) => Split(replaceKey, Prefix);
    public static (string Harness, string Session)? Done(string? replaceKey) => Split(replaceKey, DonePrefix);
    public static (string Harness, string Session)? Started(string? replaceKey) => Split(replaceKey, StartPrefix);

    // The tool any notice of an agent's session is from: an approval or a question (Ask), a finished turn ("agent-done:<harness>:
    // <session>", AgentKeysWire.Done) or its start (Start). Null for every other notice.
    public static string? Harness(string? replaceKey) => (Split(replaceKey, Prefix) ?? Split(replaceKey, DonePrefix) ?? Split(replaceKey, StartPrefix))?.Harness;

    private static (string Harness, string Session)? Split(string? replaceKey, string prefix)
    {
        if (replaceKey is null || !replaceKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        int split = replaceKey.IndexOf(':', prefix.Length);
        return split > prefix.Length && split < replaceKey.Length - 1 ? (replaceKey[prefix.Length..split], replaceKey[(split + 1)..]) : null;
    }
}
