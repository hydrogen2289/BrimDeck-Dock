using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// A coding agent's hook inside WSL while the distribution's agent runs (group "wsl-agent"): brim sends over the agent's CLI
// socket (WslCliSocket, here over a real Unix socket), the agent hands the message on, and BrimDeck takes it in as it takes
// the same message from the pipe (AgentAsks, NoticeIntake). Every check of the group runs; the group then fails with all
// that failed.
internal static class WslAgentRelayTests
{
    public static async Task Run(Action<string, bool> check)
    {
        var failed = new List<string>();
        void Check(string name, bool condition)
        {
            try { check(name, condition); }
            catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); failed.Add(name); }
        }
        await AgentThroughSocket(Check);
        await HookThroughSocket(Check);
        await OldAgent(Check);
        AsksThroughAgent(Check);
        Refusals(Check);
        QuickHelper(Check);
        if (failed.Count > 0) throw new InvalidOperationException("FAIL: " + failed.Count + " check(s) of the wsl-agent group: " + string.Join(" | ", failed));
    }

    // An agent's CLI socket on a real Unix socket: each connection is served by WslCliSocket.ServeAsync, which hands what it
    // relays to relay (BrimDeck's side) and answers a status itself.
    private sealed class Agent : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bd-wslrelay-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        public List<NoticeMessage> Relayed { get; } = [];

        // serve: how one connection is served; WslCliSocket.ServeAsync with relay unless an older agent is played.
        public Agent(Func<NoticeMessage, NoticeMessage> relay, Func<Stream, CancellationToken, Task>? serve = null)
        {
            _listener.Bind(new UnixDomainSocketEndPoint(Path));
            _listener.Listen(8);
            serve ??= (stream, token) => WslCliSocket.ServeAsync(stream, message =>
            {
                lock (Relayed) Relayed.Add(message);
                return Task.FromResult(relay(message));
            }, () => "agent server", (_, _) => Task.CompletedTask, token);
            _accepting = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    Socket client;
                    try { client = await _listener.AcceptAsync(_stop.Token); }
                    catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
                    _ = Task.Run(async () => { using (client) await using (var stream = new NetworkStream(client)) await serve(stream, _stop.Token); });
                }
            });
        }

        // brim inside the distribution, sending over this socket as the agent's brim does (ViaSocketAsync).
        public NotifySender Sender(string? hookInput = null) => new("test", async message =>
        {
            message.EventId ??= Guid.NewGuid().ToString("N");
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path));
            await using var stream = new NetworkStream(socket);
            return (await NoticeFrames.ExchangeAsync(stream, message, TimeSpan.FromSeconds(5))).Reply;
        }, _ => (null, 1, false), "unreachable", "not receiving")
        {
            Name = "brim",
            Input = hookInput is null ? null : () => new MemoryStream(Encoding.UTF8.GetBytes(hookInput))
        };

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Dispose();
            try { await _accepting; } catch (Exception) { }
            try { File.Delete(Path); } catch (IOException) { }
        }
    }

    private static async Task<(int Code, string Printed, string Errors, long Ms)> Brim(NotifySender sender, params string[] args)
    {
        var (output, error) = (Console.Out, Console.Error);
        var (printed, errors) = (new StringWriter(), new StringWriter());
        Console.SetOut(printed); Console.SetError(errors);
        var clock = Stopwatch.StartNew();
        try
        {
            var run = NotifyCli.RunAsync(BrimCommandLine.Parse(args), sender);
            int code = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))) == run ? await run : -1;
            return (code, printed.ToString(), errors.ToString(), clock.ElapsedMilliseconds);
        }
        finally { Console.SetOut(output); Console.SetError(error); }
    }

    private static NoticeMessage Accept(NoticeMessage message) => NoticeProtocol.Reply(NoticeResults.Accepted, null, message.EventId);

    // brim agent report through the agent reaches BrimDeck and is answered (T1-W3).
    private static async Task AgentThroughSocket(Action<string, bool> check)
    {
        await using var agent = new Agent(Accept);
        var report = await Brim(agent.Sender(), "agent", "report", "--tool", "WSL Script", "--session", "r1", "--state", "working", "--title", "via socket");
        check("WSL agent: brim agent report through the agent's socket is delivered (exit 0, nothing refused)", report.Code == 0 && report.Errors.Length == 0);
        check("WSL agent: the report reaches BrimDeck's side as an agent message with its tool, session and state",
            agent.Relayed is [{ Type: NoticeTypes.Agent, Session: "r1", State: "working", Title: "via socket" } relayed] && !string.IsNullOrEmpty(relayed.AppId));
        var status = await Brim(agent.Sender(), "status");
        check("WSL agent: status is still answered by the agent itself", status.Code == 0 && status.Printed.Contains("agent server") && agent.Relayed.Count == 1);
        // A type the agent does not hand on is still refused there, and never reaches BrimDeck.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(agent.Path));
        await using var stream = new NetworkStream(socket);
        var (bogus, _) = await NoticeFrames.ExchangeAsync(stream, new NoticeMessage { Type = "bogus", EventId = "b1" }, TimeSpan.FromSeconds(5));
        check("WSL agent: an unknown type is refused as unknown-type and not handed on",
            bogus is { Result: NoticeResults.Rejected, Detail: "unknown-type" } && agent.Relayed.Count == 1 && WslCliSocket.Relays(NoticeTypes.Agent) && !WslCliSocket.Relays("bogus"));
    }

    // brim hook through the agent: the session's state is applied by BrimDeck as the pipe's is (AgentCenter: AgentSessions).
    private static async Task HookThroughSocket(Action<string, bool> check)
    {
        var sessions = new AgentSessions();
        await using var agent = new Agent(message =>
        {
            lock (sessions) sessions.Apply(message, DateTimeOffset.UtcNow);
            return Accept(message);
        });
        var start = await Brim(agent.Sender("{\"hook_event_name\":\"SessionStart\",\"session_id\":\"cc-w\",\"cwd\":\"/home/u/demo\",\"transcript_path\":\"/home/u/cc-w.jsonl\",\"source\":\"startup\"}"), "hook", "claude");
        var prompt = await Brim(agent.Sender("{\"hook_event_name\":\"UserPromptSubmit\",\"session_id\":\"cc-w\",\"cwd\":\"/home/u/demo\",\"transcript_path\":\"/home/u/cc-w.jsonl\",\"prompt\":\"中文 prompt 🚀\"}"), "hook", "claude");
        AgentSession? session;
        lock (sessions) session = sessions.Find("claude", "cc-w");
        check("WSL agent: Claude Code's hooks through the agent give BrimDeck the session, working on its prompt, in its project",
            start.Code == 0 && prompt.Code == 0 && session is { State: AgentState.Working, Prompt: "中文 prompt 🚀", Project: "demo" });
        var end = await Brim(agent.Sender("{\"hook_event_name\":\"SessionEnd\",\"session_id\":\"cc-w\",\"cwd\":\"/home/u/demo\",\"reason\":\"exit\"}"), "hook", "claude");
        lock (sessions) session = sessions.Find("claude", "cc-w");
        // An ended session stays one row, idle (AgentSessions.Apply), as one ended through the pipe does.
        check("WSL agent: the session's end through the agent leaves it idle", end.Code == 0 && session is { State: AgentState.Idle } && agent.Relayed.Count >= 3);
    }

    // An agent of an earlier BrimDeck, which refuses agent messages: the hook still exits 0 at once and prints nothing, and
    // brim agent report says it was refused; nothing hangs.
    private static async Task OldAgent(Action<string, bool> check)
    {
        await using var agent = new Agent(Accept, async (stream, token) =>
        {
            while (await NoticeFrames.ReadMessageAsync(stream, token) is { } message)
                await NoticeFrames.WriteAsync(stream, message.Type is NoticeTypes.Notify or NoticeTypes.List or NoticeTypes.Remove
                    ? NoticeProtocol.Reply(NoticeResults.Accepted, null, message.EventId) : NoticeProtocol.Reply(NoticeResults.Rejected, "unknown-type", message.EventId), token);
        });
        var hook = await Brim(agent.Sender("{\"hook_event_name\":\"UserPromptSubmit\",\"session_id\":\"old\",\"cwd\":\"/x\",\"prompt\":\"p\"}"), "hook", "claude");
        var report = await Brim(agent.Sender(), "agent", "report", "--tool", "X", "--session", "o1", "--state", "working");
        check("WSL agent: an older agent that refuses agent messages leaves the hook to exit 0 at once with nothing printed",
            hook.Code == 0 && hook.Printed.Trim().Length == 0 && hook.Ms < 5000);
        check("WSL agent: brim agent report through an older agent says it was refused (exit 2)", report.Code == NotifyCli.Refused && report.Errors.Contains("unknown-type"));
    }

    // The ask a hook sends to be answered: captured as brim hook makes it.
    private static NoticeMessage Ask(string format, string hookInput)
    {
        NoticeMessage? ask = null;
        var sender = new NotifySender("test", message => Task.FromResult<NoticeMessage?>(NoticeProtocol.Reply(NoticeResults.Accepted, null, message.EventId)), _ => (null, 1, false), "", "")
        {
            SendWaiting = message => { ask = message; return Task.FromResult<(NoticeMessage?, NoticeMessage?)>((NoticeProtocol.Reply(NoticeResults.Accepted, null, message.EventId), null)); },
            Input = () => new MemoryStream(Encoding.UTF8.GetBytes(hookInput))
        };
        var output = Console.Out;
        Console.SetOut(new StringWriter());
        try { NotifyCli.RunAsync(BrimCommandLine.Parse(["hook", format]), sender).Wait(TimeSpan.FromSeconds(10)); }
        finally { Console.SetOut(output); }
        return ask ?? throw new InvalidOperationException("FAIL: brim hook " + format + " sent no ask");
    }

    private static string Permission(string session) => "{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"" + session + "\",\"cwd\":\"/home/u/demo\",\"transcript_path\":\"/home/u/" + session
        + ".jsonl\",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"echo hi\",\"description\":\"Say hi\"}}";

    // An approval through the agent is planned as the same approval from the pipe: the tool's icon, and the wait the user's
    // rules give (T1-W4). Codex by default is only told, so its hook returns at once and Codex asks in its own window.
    private static void AsksThroughAgent(Action<string, bool> check)
    {
        var settings = new DeckSettings();
        string? Icon(string? key) => AgentKeys.Harness(key) is { } harness ? "agent:" + harness : null;
        var codex = AgentAsks.FromAgent(Ask("codex", Permission("cx-1")), "Ubuntu", true, settings, Icon);
        check("WSL agent: Codex's approval through the agent is only told by default, so its hook does not wait",
            codex.Wait is { Kind: AgentWaitKind.Tell } && !codex.Input.Awaited && codex.Input.Actions.Count == 0);
        check("WSL agent: Codex's approval through the agent carries Codex's icon and the distribution's key",
            codex.Input.IconRef == "agent:codex" && codex.Input.AppKey == NoticeKeys.Cli("Ubuntu", "Codex") && codex.Input.Distro == "Ubuntu");
        settings.AgentApprovalsHeld.Add("codex");
        var held = AgentAsks.FromAgent(Ask("codex", Permission("cx-2")), "Ubuntu", true, settings, Icon);
        check("WSL agent: chosen to be answered on the island, Codex's approval waits until answered",
            held.Wait is { Kind: AgentWaitKind.Answer } && held.Input.Awaited);
        var claude = AgentAsks.FromAgent(Ask("claude", Permission("cc-1")), "Ubuntu", true, settings, Icon);
        check("WSL agent: Claude Code's approval through the agent waits beside its own prompt, with Claude's icon",
            claude.Wait is { Kind: AgentWaitKind.Answer } && claude.Input.Awaited && claude.Input.IconRef == "agent:claude");
        // The same ask through the pipe (the helper, without the agent) and through the agent: the same plan.
        var askPipe = Ask("codex", Permission("cx-3"));
        askPipe.Distro = "Ubuntu";
        var askAgent = Ask("codex", Permission("cx-3"));
        settings.AgentApprovalsHeld.Clear();
        var pipe = AgentAsks.FromPipe(askPipe, settings, Icon);
        var viaAgent = AgentAsks.FromAgent(askAgent, "Ubuntu", true, settings, Icon);
        check("WSL agent: an approval through the agent is planned as the same approval through the pipe",
            pipe.Wait == viaAgent.Wait && pipe.Input.AppKey == viaAgent.Input.AppKey && pipe.Input.IconRef == viaAgent.Input.IconRef
            && pipe.Input.Awaited == viaAgent.Input.Awaited && pipe.Input.ReplaceKey == viaAgent.Input.ReplaceKey && pipe.Input.Body == viaAgent.Input.Body);
        var plain = AgentAsks.FromAgent(new NoticeMessage { Origin = "cli", AppName = "b", EventId = "n1", Title = "Build", Wait = true, Actions = [new() { Key = "ok", Label = "OK" }] }, "Ubuntu", true, settings, Icon);
        check("WSL agent: a notice that is no coding agent's ask still waits as it asked, without a tool's icon",
            plain.Wait is null && plain.Input.Awaited && plain.Input.IconRef is null);
    }

    // What BrimDeck refuses from a distribution's agent, and when the sender hears why.
    private static void Refusals(Action<string, bool> check)
    {
        var report = new NoticeMessage { Type = NoticeTypes.Agent, Origin = "cli", EventId = "a1", AppId = "claude", Session = "s", State = "working" };
        var notice = new NoticeMessage { Type = NoticeTypes.Notify, Origin = "cli", EventId = "n1", Title = "t" };
        check("WSL agent: a session's report is taken with notices switched off, as from the pipe",
            NoticeIntake.RefusalFromAgent(report, noticesOn: false, distroOn: true) is null && NoticeIntake.RefusalFromAgent(report, true, true) is null);
        check("WSL agent: a report from a distribution not switched on is refused, and so is one that is not valid",
            NoticeIntake.RefusalFromAgent(report, true, distroOn: false) == "distro-off" && NoticeIntake.RefusalFromAgent(new NoticeMessage { Type = NoticeTypes.Agent, Origin = "cli", EventId = "a2", AppId = "claude" }, true, true) is not null);
        check("WSL agent: a notice is still refused with notices off, before the distribution is looked at",
            NoticeIntake.RefusalFromAgent(notice, false, false) == "notices-off" && NoticeIntake.RefusalFromAgent(notice, true, false) == "distro-off");
        check("WSL agent: a refused report is answered, so brim hears why at once instead of waiting for the agent's no-reply",
            NoticeIntake.AnswersFromAgent(report) && NoticeIntake.AnswersFromAgent(notice) && !NoticeIntake.AnswersFromAgent(new NoticeMessage { Type = NoticeTypes.Agent, Origin = "dbus", EventId = "x" }));
        // Bridge-layer frame reader (ReadAgentFramesAsync) must answer malformed CLI agent messages with bad-agent immediately
        // instead of dropping silently and letting the Linux relay wait 8s for no-reply, while still forwarding subsequent valid frames.
        using (var bridgeStream = new MemoryStream())
        {
            var badAgent = new NoticeMessage { Type = NoticeTypes.Agent, Origin = "cli", EventId = "bad-1", AppId = "claude" };
            NoticeFrames.WriteAsync(bridgeStream, badAgent).GetAwaiter().GetResult();
            NoticeFrames.WriteAsync(bridgeStream, report).GetAwaiter().GetResult();
            bridgeStream.Position = 0;
            var sent = new List<NoticeMessage>();
            var received = new List<NoticeMessage>();
            NoticeIntake.ReadAgentFramesAsync(bridgeStream, new IntakeGate(30, TimeSpan.FromSeconds(10)), sent.Add, _ => { }, received.Add, _ => { }).GetAwaiter().GetResult();
            check("WSL agent: bridge ReadAgentFramesAsync replies bad-agent for malformed CLI agent frames and forwards valid frames",
                sent is [{ Result: NoticeResults.Rejected, Detail: "bad-agent", EventId: "bad-1" }]
                && received is [{ Type: NoticeTypes.Agent, EventId: "a1", Session: "s" }]);
        }
        // Forwarding from a WSL link restores the authoritative connection distro (even after the Linux agent cleared message.Distro)
        // so downstream attribution (e.g. Ubuntu vs Windows) only updates the Ubuntu entry.
        var clearedReport = new NoticeMessage { Type = NoticeTypes.Agent, Origin = "cli", EventId = "a3", AppId = "claude", Session = "s-u", State = "working", Distro = null };
        NoticeMessage? delivered = null;
        var seenEntries = new HashSet<string>(StringComparer.Ordinal);
        var dispatchReply = NoticeIntake.DispatchAgentReport(clearedReport, "Ubuntu", admitted: true, msg =>
        {
            delivered = msg;
            seenEntries.Add(string.IsNullOrWhiteSpace(msg.Distro) ? msg.AppId! : $"wsl:{msg.Distro}:{msg.AppId}");
            return Task.FromResult(NoticeProtocol.Reply(NoticeResults.Accepted, null, msg.EventId));
        }).GetAwaiter().GetResult();
        check("WSL agent: DispatchAgentReport restores connection distro so Ubuntu reports update only the Ubuntu entry, never Windows",
            dispatchReply is { Result: NoticeResults.Accepted, EventId: "a3" }
            && delivered is { Distro: "Ubuntu", AppId: "claude" }
            && seenEntries.Contains("wsl:Ubuntu:claude") && !seenEntries.Contains("claude"));
        var gate = new IntakeGate(1, TimeSpan.FromSeconds(10));
        bool first = NoticeIntake.AdmitFromAgent(gate, report, 0, out _);
        bool second = NoticeIntake.AdmitFromAgent(gate, report, 1, out var refusal);
        check("WSL agent: reports count against the link's limit, and one over it is answered rate-limited",
            first && !second && refusal is { Result: NoticeResults.Rejected, Detail: "rate-limited", EventId: "a1" });
    }

    // brim hook without the agent goes through BrimDeck.Notify.exe --stdio; the hook's helper waits for the pipe as briefly as a
    // hook on Windows does (T1-W7), and an earlier helper, which reads no such variable, waits as before.
    private static void QuickHelper(Action<string, bool> check)
    {
        var environment = new Dictionary<string, string?> { ["WSLENV"] = "USERPROFILE/p" };
        WslLink.MarkQuick(environment);
        check("WSL agent: a hook's helper is told to wait briefly, and the variable crosses into Windows (WSLENV)",
            environment.GetValueOrDefault(WslLink.QuickVariable) == "1" && environment["WSLENV"] == "USERPROFILE/p:" + WslLink.QuickVariable);
        var empty = new Dictionary<string, string?>();
        WslLink.MarkQuick(empty);
        WslLink.MarkQuick(empty);
        check("WSL agent: without WSLENV it becomes the only entry, and marking twice adds it once", empty.GetValueOrDefault("WSLENV") == WslLink.QuickVariable);
        check("WSL agent: the helper waits 400 ms for a hook's message, 2 s for any other",
            WslLink.HelperPipeWait("1") == 400 && WslLink.HelperPipeWait(null) == 2000 && WslLink.HelperPipeWait("0") == 2000);
    }
}
