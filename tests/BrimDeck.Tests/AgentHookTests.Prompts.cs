using System.Text;
using System.Text.Json;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// Approval choices, questions and completion events from session transcripts.
internal static partial class AgentHookTests
{
    private static void Asks(Action<string, bool> check)
    {
        const string runs = """{"hook_event_name":"PermissionRequest","session_id":"s","tool_name":"Bash","tool_input":{"command":"rm x"}}""";
        var codex = AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input(runs), chinese: false).Ask!;
        check("Asks: approval reports whether its tool holds its own prompt back",
            codex.Holds == true && Tool("commandcode", runs).Ask is { Holds: true } && Claude(runs).Ask is { Holds: null } && Tool("zcode", runs).Ask is { Holds: null }
            && AgentHook.Plan(AgentHookFormats.CodeBuddy, "workbuddy", "WorkBuddy", Input(runs), true).Ask is { Holds: true }
            && AgentHook.Plan(AgentHookFormats.OpenCode, "opencode", "OpenCode", Input(runs), true).Ask is { Holds: null });

        var settings = new DeckSettings();
        var asked = Tool("qoder", Asking("PreToolUse")).Ask!;
        var unknown = Tool("my-tool", Asking("PreToolUse")).Ask!;
        bool defaultTold = AgentAsks.OnlyTold(settings, codex) && !AgentAsks.OnlyTold(settings, Claude(runs).Ask!) && !AgentAsks.OnlyTold(settings, unknown);
        settings.AgentApprovalsHeld.Add("codex");
        settings.AgentApprovalsHeld.Add("qoder");
        bool approvalOnly = !AgentAsks.OnlyTold(settings, codex) && AgentAsks.OnlyTold(settings, asked);
        settings.AgentQuestionsHeld.Add("qoder");
        check("Asks: held approvals and questions are opted in separately; non-holding and unknown tools wait",
            defaultTold && approvalOnly && !AgentAsks.OnlyTold(settings, asked));

        AgentAsks.Tell(codex);
        AgentAsks.Tell(asked);
        check("Asks: told-only strips waiting/actions/questions while keeping persistent notice metadata",
            codex is { Wait: null, Holds: null, Actions: null, Questions: null, TimeoutMs: null, Level: "persistent", Code: "rm x", ReplaceId: "agent:codex:s" }
            && asked is { Wait: null, Questions: null, Actions: null, Body: "Q?" }
            && NoticeIntake.FromPipe(codex) is { Awaited: false, Questions.Count: 0 });

        var approval = Claude("""{"hook_event_name":"PermissionRequest","session_id":"s","tool_name":"Bash","tool_input":{"command":"npm test","description":"Run"}}""");
        var ran = Claude("""{"hook_event_name":"PostToolUse","session_id":"s","tool_name":"Bash","tool_input":{"description":"Run","command":"npm test"},"tool_response":{"exit":0}}""");
        var other = Claude("""{"hook_event_name":"PostToolUse","session_id":"s","tool_name":"Bash","tool_input":{"command":"ls"}}""");
        check("Calls: approval and tool result share a deterministic call stamp regardless of key order or casing",
            approval.Report?.Call is { Length: 16 } mark && ran.Report?.Call == mark && approval.Answered?.Call == mark
            && other.Report?.Call != mark && Claude("""{"hook_event_name":"PostToolUse","session_id":"s","tool_name":"Read","tool_input":{"command":"npm test","description":"Run"}}""").Report?.Call != mark
            && Tool("zcode", """{"hookEventName":"PostToolUseFailure","sessionId":"s","toolName":"Bash","toolInput":{"command":"npm test","description":"Run"}}""").Report?.Call == mark
            && Claude("""{"hook_event_name":"PostToolUse","session_id":"s"}""").Report is { State: "working", Call: null });
        check("Calls: question stamp matches its PostToolUse result even with answers added",
            Tool("zcode", Asking("PreToolUse")).Report?.Call is { } question
            && Tool("zcode", Asking("PostToolUse").Replace("\"tool_input\":{", "\"tool_input\":{\"answers\":{\"Q?\":\"A\"},")).Report?.Call == question
            && AgentHook.Stamp(null, default) is null);
    }

    // Approval suggestions beyond allow-once, tool-specific replies, and regression check for keeping >4 approval buttons (0062983f).
    private static void Offers(Action<string, bool> check)
    {
        const string suggested = """
            {"hook_event_name":"PermissionRequest","session_id":"s","tool_name":"Bash","tool_input":{"command":"echo OK > D:/t/opt.txt"},"permission_suggestions":[
            {"type":"addRules","rules":[{"toolName":"Bash","ruleContent":"echo OK *"}],"behavior":"allow","destination":"localSettings"},
            {"type":"addDirectories","directories":["D:\\t"],"destination":"session"},
            {"type":"addRules","rules":[{"toolName":"Bash","ruleContent":"rm *"}],"behavior":"deny","destination":"localSettings"},
            {"type":"setMode","mode":"acceptEdits","destination":"session"}]}
            """;
        var plan = Tool("qoder", suggested);
        var actions = plan.Ask!.Actions!;
        JsonElement Updated(string key) => JsonDocument.Parse(plan.Reply(Chosen(key))!).RootElement.GetProperty("hookSpecificOutput").GetProperty("decision");
        check("Offers: allow suggestions become indexed buttons (deny rules filtered) and reply returns only the chosen suggestion",
            actions.Select(a => a.Key).SequenceEqual([AgentHook.Allow, AgentHook.Deny, AgentHook.AlwaysAllow, AgentHook.AlwaysAllow + ":1", AgentHook.AlwaysAllow + ":2"])
            && Updated(AgentHook.AlwaysAllow + ":1").GetProperty("updatedPermissions") is var u1 && u1.GetArrayLength() == 1 && u1[0].GetProperty("type").GetString() == "addDirectories"
            && Updated(AgentHook.AlwaysAllow + ":2").GetProperty("updatedPermissions")[0].GetProperty("mode").GetString() == "acceptEdits"
            && !Updated(AgentHook.Allow).TryGetProperty("updatedPermissions", out _) && plan.Reply(Chosen(AgentHook.AlwaysAllow + ":3")) is null);

        // Regression 0062983f: agent approvals keep all actions (>4) via pipe, WSL agent, and holding tools (never truncating Terminal).
        var viaPipe = NoticeIntake.FromPipe(plan.Ask);
        var viaAgent = NoticeIntake.FromAgent(plan.Ask, "Ubuntu-26.04", agentIsServer: true);
        var holdingAsk = new NoticeMessage
        {
            AppName = "Qoder IDE", ReplaceId = AgentKeysWire.For("qoder", "s-hold"), Wait = true, Holds = true,
            Actions =
            [
                new() { Key = AgentHook.Allow, Label = "Allow", Style = NoticeActionTypes.Primary },
                new() { Key = AgentHook.Deny, Label = "Deny" },
                new() { Key = AgentHook.AlwaysAllow, Label = "Offer 1" },
                new() { Key = AgentHook.AlwaysAllow + ":1", Label = "Offer 2" },
                new() { Key = AgentHook.AlwaysAllow + ":2", Label = "Offer 3" },
                new() { Key = AgentHook.Terminal, Label = "Handle in Qoder IDE" }
            ]
        };
        var held = NoticeIntake.FromPipe(holdingAsk);
        check("Offers: agent approvals keep all actions past the 4-button cap via pipe, WSL agent, and holding tools",
            viaPipe.Actions.Count == 5 && viaPipe.Actions.Any(a => a.Key == AgentHook.AlwaysAllow + ":2")
            && viaAgent.Actions.Count == 5 && viaAgent.Actions.Any(a => a.Key == AgentHook.AlwaysAllow + ":2")
            && held.Actions.Count == 6 && held.Actions[^1].Key == AgentHook.Terminal);

        string Moded(string mode) => suggested.Replace("\"session_id\":\"s\",", "\"session_id\":\"s\",\"permission_mode\":\"" + mode + "\",");
        var claude = Claude(Moded("default"));
        var auto = claude.Ask!.Actions!.Single(a => a.Key == AgentHook.AlwaysAllow + ":3");
        var switched = JsonDocument.Parse(claude.Reply(Chosen(auto.Key))!).RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("updatedPermissions")[0];
        check("Offers: Claude Code synthesizes switch-to-auto-mode only in eligible modes without duplicating tool suggestion",
            switched.GetProperty("type").GetString() == "setMode" && switched.GetProperty("mode").GetString() == "auto" && switched.GetProperty("destination").GetString() == "session"
            && Claude(Moded("plan")).Ask!.Actions!.Count == 5 && Claude(suggested).Ask!.Actions!.Count == 5
            && Tool("qoder", Moded("default")).Ask!.Actions!.Count == 5
            && Claude(Moded("default").Replace("\"mode\":\"acceptEdits\"", "\"mode\":\"auto\"")).Ask!.Actions!.Count == 5);

        const string zcodeAsks = """{"hookEventName":"PermissionRequest","sessionId":"s","mode":"build","permission_mode":"build","toolName":"Bash","tool_name":"Bash","toolInput":{"command":"echo OK > D:/t/a.txt"},"tool_input":{"command":"echo OK > D:/t/a.txt"}}""";
        var zcode = Tool("zcode", zcodeAsks);
        var rule = JsonDocument.Parse(zcode.Reply(Chosen(AgentHook.AlwaysAllow))!).RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("updatedPermissions")[0];
        check("Offers: ZCode synthesizes addRules without destination only in build mode with a command",
            rule.EnumerateObject().Select(p => p.Name).SequenceEqual(["type", "behavior", "rules"])
            && rule.GetProperty("rules")[0].GetProperty("ruleContent").GetString() == "echo OK > D:/t/a.txt"
            && !Tool("zcode", zcodeAsks.Replace("\"build\"", "\"guarded\"")).Ask!.Actions!.Any(a => a.Key == AgentHook.AlwaysAllow)
            && !Tool("codeagent", zcodeAsks).Ask!.Actions!.Any(a => a.Key == AgentHook.AlwaysAllow));

        const string extra = "\"extra\":{\"email\":\"a@b.c\"},\"request_set_id\":\"r\",";
        string Ide(string json) => json.Replace("{\"hook_event_name\"", "{" + extra + "\"hook_event_name\"");
        var ideApproval = Tool("qoder", Ide("""{"hook_event_name":"PermissionRequest","session_id":"s","tool_name":"Bash","tool_input":{"command":"echo OK"},"tool_use_id":"t1"}"""));
        var ideDeny = JsonDocument.Parse(ideApproval.Reply(Chosen(AgentHook.Deny))!).RootElement.GetProperty("hookSpecificOutput");
        var ideQuestion = Tool("qoder-cn", Ide(Asking("PermissionRequest")));
        check("Qoder IDE: approvals use permissionDecision, questions notify without waiting, and SessionEnd stays idle",
            ideApproval.Ask is { Holds: true } && ideDeny.GetProperty("permissionDecision").GetString() == "deny" && !ideDeny.TryGetProperty("decision", out _)
            && JsonDocument.Parse(ideApproval.Reply(Chosen(AgentHook.Allow))!).RootElement.GetProperty("hookSpecificOutput").GetProperty("permissionDecision").GetString() == "allow"
            && ideQuestion is { Ask: null, Notice: { Level: "persistent", Body: "Q?" }, Report: { State: "question", Call: { } asked } }
            && Tool("qoder-cn", Ide(Asking("PreToolUse"))) is { Ask: null, Report: null }
            && Tool("qoder-cn", Ide(Asking("PostToolUse"))).Report?.Call == asked
            && Tool("qoder", Ide("""{"hook_event_name":"SessionEnd","session_id":"s","reason":"success"}""")).Report?.State == "idle"
            && Tool("qoder", """{"hook_event_name":"SessionEnd","session_id":"s","reason":"other"}""").Report?.State == "ended");

        AgentHookPlan Codex(string json) => AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input(json), chinese: true);
        const string codexAsks = """{"hook_event_name":"PreToolUse","session_id":"m","tool_name":"request_user_input","tool_use_id":"c1","tool_input":{"questions":[{"header":"颜色","id":"color","question":"Red 还是 Blue？","options":[{"label":"Red"},{"label":"Blue"}]}]}}""";
        var codexQuestion = Codex(codexAsks);
        check("Codex: filters fork/app-generated prompts, handles Interrupt, and notifies plan-mode questions",
            Codex("""{"hook_event_name":"SessionStart","session_id":"f","cwd":"D:\\p","source":"fork","transcript_path":null}""") is { Report: null, Notice: null }
            && Codex("""{"hook_event_name":"UserPromptSubmit","session_id":"f","cwd":"D:\\p","transcript_path":null,"prompt":"This is an app-generated request for a suggestion"}""").Report is null
            && Codex("""{"hook_event_name":"UserPromptSubmit","session_id":"e","cwd":"D:\\p","transcript_path":null,"prompt":"Reply OK"}""").Report?.State == "working"
            && Codex("""{"hook_event_name":"Interrupt","session_id":"m","turn_id":"t"}""").Report?.State == "idle"
            && codexQuestion is { Ask: null, Notice: { Title: "颜色", Body: "Red 还是 Blue？" }, Report: { State: "question", Call: { } call } }
            && Codex(codexAsks.Replace("PreToolUse", "PostToolUse")).Report is { State: "working" } result && result.Call == call);
    }

    private static void Transcripts(Action<string, bool> check)
    {
        const string use = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"ok"},{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"description":"Run","command":"npm test"}}]}}""";
        const string result = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","is_error":true,"content":"User rejected tool use"}]}}""";
        const string stop = """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}""";
        string call = AgentHook.Stamp("Bash", Input("""{"command":"npm test","description":"Run"}"""))!;
        var ids = new HashSet<string>();
        var none = new HashSet<string>();
        AgentTranscripts.Calls(Input(use), "Bash", call, ids);
        AgentTranscripts.Calls(Input(use), "Write", call, none);
        check("Transcript: matches tool_use by stamp, tool_result by call id, and user interruption records only",
            ids.SetEquals(["toolu_1"]) && none.Count == 0 && AgentTranscripts.Result(Input(result), ids) && !AgentTranscripts.Result(Input(result), new HashSet<string> { "toolu_2" })
            && AgentTranscripts.Interrupted(Input(stop)) && AgentTranscripts.Interrupted(Input("""{"type":"user","message":{"content":"[Request interrupted by user]"}}"""))
            && !AgentTranscripts.Interrupted(Input("""{"type":"assistant","message":{"content":[{"type":"text","text":"[Request interrupted by user]"}]}}"""))
            && !AgentTranscripts.Interrupted(Input("""{"type":"user","message":{"content":[{"type":"text","text":"why did it say [Request interrupted by user]?"}]}}"""))
            && AgentTranscripts.Record("{broken") is null);

        string folder = Path.Combine(Path.GetTempPath(), "BrimDeck-Tests-transcript-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string file = Path.Combine(folder, "tail.jsonl"), missing = Path.Combine(folder, "none.jsonl");
            File.WriteAllText(file, use + "\n" + "{\"type\":\"x\"");
            var tail = new TranscriptTail(file, 0);
            var first = tail.Read();
            File.AppendAllText(file, "}\n" + stop + "\r\n");
            var second = tail.Read();
            bool rangeOk = AgentTranscripts.Lines(file, 0, use.Length + 5).SequenceEqual([use]);
            File.WriteAllText(file, "short\n");
            check("Transcript: tails complete lines, handles rewrite truncation, and tolerates missing files",
                first.SequenceEqual([use]) && second.SequenceEqual(["{\"type\":\"x\"}", stop]) && rangeOk
                && tail.Read().Count == 0 && tail.Position == 6 && new TranscriptTail(missing, 0).Read().Count == 0 && AgentTranscripts.Length(missing) == -1);

            // Codex: the last turn's reviewer, read from the end past long lines and across blocks; an approval of an
            // automatically reviewed turn is left to Codex at once.
            static string Turn(string reviewer) => """{"timestamp":"t","type":"turn_context","payload":{"approval_policy":"on-request","approvals_reviewer":"R","sandbox_policy":{"type":"workspace-write"}}}""".Replace("R", reviewer);
            string rollout = Path.Combine(folder, "rollout.jsonl"), quoted = """{"type":"response_item","payload":{"output":"\"type\":\"turn_context\" \"approvals_reviewer\":\"user\""}}""";
            string longLine = """{"type":"response_item","payload":{"output":"X"}}""".Replace("X", new string('x', 3 << 20));
            File.WriteAllText(rollout, Turn("user") + "\n" + longLine + "\n" + Turn("auto_review") + "\n" + longLine + "\n" + quoted + "\n" + longLine + "\n");
            string? auto = CodexTranscripts.Reviewer(rollout);
            string codexAsk = "{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"t\",\"permission_mode\":\"default\",\"transcript_path\":" + JsonSerializer.Serialize(rollout)
                + ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"git push\"}}";
            var reviewed = AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input(codexAsk), true);
            File.AppendAllText(rollout, Turn("user") + "\n" + "{\"type\":\"event_msg\"}\n");
            string? user = CodexTranscripts.Reviewer(rollout);
            var asked = AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input(codexAsk), true);
            File.WriteAllText(rollout, Turn("guardian_subagent") + "\n" + longLine);
            check("Codex transcript: reads the last turn's approvals reviewer, and leaves automatically reviewed approvals to Codex",
                auto == "auto_review" && reviewed is { Ask: null, Report: null, Notice: null } && user == "user" && asked.Ask is { Wait: true, Holds: true }
                && CodexTranscripts.AutoReviewed(rollout) && CodexTranscripts.Reviewer(missing) is null && CodexTranscripts.Reviewer(null) is null
                && AgentHook.Plan(AgentHookFormats.Claude, "claude", "Claude Code", Input(codexAsk), true).Ask is { Wait: true });

            // The Qoder IDE: a subagent's calls and approvals are its parent's while the parent's Agent call has no result; a
            // session's own transcript, or a parent whose call ended, leaves the event to its own session.
            string qoder = Path.Combine(folder, "qoder"); Directory.CreateDirectory(qoder);
            string parentFile = Path.Combine(qoder, "p1.jsonl"), childFile = Path.Combine(qoder, "c1.jsonl"), otherFile = Path.Combine(qoder, "o1.jsonl");
            const string meta = """{"type":"session_meta","sessionId":"p1","data":{}}""";
            const string agentCall = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"call_a","name":"Agent","input":{"description":"Write","prompt":"echo ok"}}]}}""";
            const string agentDone = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"call_a","content":"done"}]}}""";
            File.WriteAllText(otherFile, """{"type":"progress","data":{"hookEvent":"SessionStart"}}""" + "\n" + use + "\n");
            File.WriteAllText(parentFile, meta + "\n" + agentCall + "\n" + """{"type":"progress","data":{"hookEvent":"SubagentStart"}}""" + "\n");
            File.WriteAllText(childFile, """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"call_b","name":"Bash","input":{"command":"echo ok"}}]}}""" + "\n");
            File.SetLastWriteTimeUtc(otherFile, DateTime.UtcNow.AddMinutes(-1));
            string QoderEvent(string evt, string sid, string file) => "{\"hook_event_name\":\"" + evt + "\",\"session_id\":\"" + sid + "\",\"cwd\":\"d:\\\\x\\\\app\",\"transcript_path\":"
                + JsonSerializer.Serialize(file) + ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"echo ok\"},\"tool_use_id\":\"call_b\",\"extra\":{\"user\":{}}}";
            AgentHookPlan Qoder(string evt, string sid, string file, string id = "qoder-cn") => AgentHook.Plan(AgentHookFormats.Claude, id, "Qoder CN", Input(QoderEvent(evt, sid, file)), true);
            var childPost = Qoder("PostToolUse", "c1", childFile);
            var childAsk = Qoder("PermissionRequest", "c1", childFile);
            var childEnd = Qoder("SessionEnd", "c1", childFile);
            var parentPost = Qoder("PostToolUse", "p1", parentFile);
            var appPost = AgentHook.Plan(AgentHookFormats.Claude, "qoder-cn", "Qoder CN", Input(QoderEvent("PostToolUse", "c1", childFile).Replace(",\"extra\":{\"user\":{}}", "")), true);
            var found = QoderTranscripts.Parent(childFile);
            File.AppendAllText(parentFile, agentDone + "\n");
            var afterDone = Qoder("PostToolUse", "c1", childFile);
            check("Qoder IDE transcript: a subagent's calls and approvals are told as the parent's while its Agent call is open, nothing else, and only in the IDE",
                found is { Session: "p1" } && childPost.Report is { Session: "p1", State: "working" } && childAsk.Report?.Session == "p1" && childAsk.Ask is not null
                && childEnd is { Report: null, Notice: null } && parentPost.Report?.Session == "p1" && appPost.Report?.Session == "c1"
                && afterDone.Report?.Session == "c1" && QoderTranscripts.Parent(parentFile) is null && QoderTranscripts.Parent(otherFile) is null
                && QoderTranscripts.Parent(missing) is null && QoderTranscripts.Parent(null) is null);

            (int Code, List<NoticeMessage> Sent, string Printed) Wait(string added)
            {
                string transcript = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".jsonl");
                File.WriteAllText(transcript, use + "\n");
                string hookInput = "{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"s1\",\"transcript_path\":" + JsonSerializer.Serialize(transcript)
                    + ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"npm test\",\"description\":\"Run\"}}";
                var sent = new List<NoticeMessage>();
                var never = new TaskCompletionSource<(NoticeMessage? Reply, NoticeMessage? Result)>();
                var sender = new NotifySender("test", message => { lock (sent) sent.Add(message); return Task.FromResult<NoticeMessage?>(NoticeProtocol.Reply(NoticeResults.Accepted)); }, _ => (null, 1, false), "", "")
                {
                    SendWaiting = message => { lock (sent) sent.Add(message); return never.Task; },
                    Input = () => new MemoryStream(Encoding.UTF8.GetBytes(hookInput))
                };
                var before = Console.Out;
                var printed = new StringWriter();
                Console.SetOut(printed);
                try
                {
                    var run = NotifyCli.RunAsync(BrimCommandLine.Parse(["hook", "claude"]), sender);
                    File.AppendAllText(transcript, added);
                    int code = run.Wait(TimeSpan.FromSeconds(10)) ? run.Result : -1;
                    lock (sent) return (code, [.. sent], printed.ToString());
                }
                finally { Console.SetOut(before); }
            }
            var answered = Wait(result + "\n");
            check("Hook watch: tool_result in transcript ends wait with working state and prints nothing",
                answered.Code == 0 && answered.Printed.Length == 0 && answered.Sent.Count == 3
                && answered.Sent[2] is { Type: NoticeTypes.Agent, State: "working", Session: "s1" } && answered.Sent[2].Call == answered.Sent[0].Call);
            var stopped = Wait(result + "\n" + stop + "\n");
            check("Hook watch: interruption in transcript ends wait with idle state",
                stopped.Code == 0 && stopped.Printed.Length == 0 && stopped.Sent.Count == 3 && stopped.Sent[2] is { Type: NoticeTypes.Agent, State: "idle" });
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }
    }
}
