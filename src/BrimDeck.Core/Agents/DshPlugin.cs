using System.Text.Json;

namespace BrimDeck.Core.Agents;

// The plugin BrimDeck writes for DeepSeek Harness (%USERPROFILE%\.dsh\brimdeck.mjs, or in DSH_HOME), and the lines of the home
// patch layer (cordis.patch.yml beside it) that load it. DeepSeek Harness has no command hooks: its desktop app, its web and
// headless runs and every other profile compose their plugins from patch layers, the home layer last, and an inserted row may name a plugin
// by its absolute path (dsh-app-boot's README; loaded so by "dsh --profile headless --patch", 0.2.2-rc.5, 2026-12-11). The plugin
// hands the sessions' events to "brim hook claude" in Claude Code's words:
//
// - session/event: a user/message whose source is "user" is the user's prompt (the instructions and context DeepSeek Harness adds
//   come as user messages of other sources); turn/end says how the turn ended (completed, aborted, error); the last
//   assistant/message is its result; tool/call and tool/result mark the work, with the call's arguments.
// - approval/request and user-questions/request are waterfalls whose last listener is DeepSeek Harness's own card: the plugin
//   listens first (prepend), so the card shows only once the plugin calls next(). An approval carries no arguments, only the
//   call's id, whose tool/call came before. A question of a subagent never comes (DeepSeek Harness refuses it); a subagent's
//   approval is told as the session that started it.
// - A subagent runs in a session of its own (its header's origin "subagent"); its turns are none of the user's, and are left out.
public static class DshPlugin
{
    public const string FileName = "brimdeck.mjs";
    // The first line of the plugin: how BrimDeck knows the file is its own, to update or delete it.
    public const string Marker = "// BrimDeck plugin for DeepSeek Harness";
    // The comment over BrimDeck's row in cordis.patch.yml, by which BrimDeck finds the row again.
    public const string PatchMarker = "# BrimDeck: loads brimdeck.mjs, which shows these sessions on the BrimDeck island. Turning DeepSeek Harness off in BrimDeck removes these lines.";
    public const string PatchFile = "cordis.patch.yml";

    public static readonly AgentPlugin Plugin = new(Marker, Text);

    public static readonly PluginRegistration Registration = new(
        p => Path.Combine(p.Under("DSH_HOME", ".dsh"), PatchFile), Registered, Unregistered, RegistrationState);

    public static string Text(string brim) => Marker + "\n" + Template.Replace("__BRIM__", JsonSerializer.Serialize(brim)).ReplaceLineEndings("\n");

    // ----- The home patch layer: a top-level YAML list of patch rows -----

    // BrimDeck's row, which inserts the plugin by its path (single-quoted: a backslash is itself, a quote is doubled).
    private static string[] Row(string plugin) => [PatchMarker, "- insert:", "    - id: brimdeck", "      name: '" + plugin.Replace("'", "''") + "'"];

    // The text with BrimDeck's row for the plugin at this path, any earlier one replaced; null when the file is not a block list
    // BrimDeck can add a row to. An empty list ("[]") gives way to the row; DeepSeek Harness fails to start on a file that is empty
    // or holds comments alone, which never comes from here.
    public static string? Registered(string? text, string plugin)
    {
        var (kept, newline) = Without(text ?? "");
        var content = kept.Select((line, at) => (Line: line, At: at)).Where(l => IsContent(l.Line)).ToList();
        if (content.Count == 1 && content[0].Line.Trim() == "[]") kept.RemoveAt(content[0].At);
        else if (content.Count > 0 && !content[0].Line.StartsWith("- ", StringComparison.Ordinal) && content[0].Line.Trim() != "-") return null;
        while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        if (kept.Count > 0) kept.Add("");
        kept.AddRange(Row(plugin));
        return string.Join(newline, kept) + newline;
    }

    // The text without BrimDeck's row. Nothing left: the file goes (an empty text); comments left alone: an empty list, which
    // DeepSeek Harness reads as no rows.
    public static string Unregistered(string text)
    {
        var (kept, newline) = Without(text);
        if (kept.Count == SplitLines(text).Count) return text;
        while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        if (kept.Count == 0) return "";
        if (!kept.Any(IsContent)) kept.Add("[]");
        return string.Join(newline, kept) + newline;
    }

    // Installed with BrimDeck's row for this plugin, Outdated with one for another, Missing without one.
    public static HookState RegistrationState(string? text, string plugin)
    {
        if (text is null) return HookState.Missing;
        var lines = SplitLines(text);
        int at = lines.FindIndex(line => line.Trim() == PatchMarker);
        if (at < 0) return HookState.Missing;
        var row = Row(plugin);
        return lines.Count >= at + row.Length && lines.Skip(at).Take(row.Length).Select(line => line.TrimEnd()).SequenceEqual(row) && (lines.Count == at + row.Length || !Continues(lines[at + row.Length]))
            ? HookState.Installed : HookState.Outdated;
    }

    // The file's lines without BrimDeck's row (its comment and the indented lines under it), and the file's line break.
    private static (List<string> Kept, string Newline) Without(string text)
    {
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : text.Length > 0 ? "\n" : Environment.NewLine;
        var lines = SplitLines(text);
        var kept = new List<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim() != PatchMarker) { kept.Add(lines[i]); continue; }
            // The row itself, then what is indented under it.
            if (i + 1 < lines.Count && lines[i + 1].TrimEnd() == "- insert:") i++;
            while (i + 1 < lines.Count && Continues(lines[i + 1])) i++;
            // The blank line BrimDeck put before its row goes with it.
            if (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        }
        return (kept, newline);
    }

    private static List<string> SplitLines(string text)
    {
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    // A line of the row above it: indented and not blank.
    private static bool Continues(string line) => line.Length > 0 && char.IsWhiteSpace(line[0]) && line.Trim().Length > 0;

    private static bool IsContent(string line) => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#');

    private const string Template = """
        // Written by BrimDeck (Settings › Notices › Agent); turning DeepSeek Harness off there deletes this file and its row in
        // cordis.patch.yml. Shows DeepSeek Harness's sessions on the BrimDeck island, and lets approvals and questions be answered there.
        import { spawn } from "node:child_process"

        const BRIM = __BRIM__
        const ARGS = ["hook", "claude", "--name", "DeepSeek Harness", "--id", "dsh"]

        // Hands one event to brim and gives back what it prints. An aborted signal stops brim, which closes the notice.
        function hook(input, signal) {
          return new Promise((resolve) => {
            let out = ""
            let child
            try {
              child = spawn(BRIM, ARGS, { windowsHide: true, stdio: ["pipe", "pipe", "ignore"] })
            } catch {
              resolve("")
              return
            }
            const stop = () => { try { child.kill() } catch {} }
            if (signal) {
              if (signal.aborted) stop()
              else signal.addEventListener("abort", stop, { once: true })
            }
            child.stdout.on("data", (data) => { out += data })
            child.on("error", () => resolve(""))
            child.on("close", () => {
              if (signal) signal.removeEventListener("abort", stop)
              resolve(out)
            })
            child.stdin.on("error", () => {})
            child.stdin.end(JSON.stringify(input))
          })
        }

        // A map that keeps its latest entries only.
        const LIMIT = 500
        const remember = (map, key, value) => {
          map.delete(key)
          map.set(key, value)
          if (map.size > LIMIT) map.delete(map.keys().next().value)
        }

        const words = (content) => (Array.isArray(content) ? content : [])
          .filter((block) => block && block.type === "text" && typeof block.text === "string").map((block) => block.text).join("\n").trim()

        const parsed = (text) => {
          try {
            const value = JSON.parse(text)
            return value && typeof value === "object" && !Array.isArray(value) ? value : {}
          } catch {
            return {}
          }
        }

        export const name = "brimdeck"

        export function apply(ctx) {
          // Tool calls by their id: the tool and its arguments.
          const calls = new Map()
          // Sessions in a turn: whether the turn was told.
          const turns = new Map()
          // The model's last words in each session's turn, and each session's working directory once it changed.
          const last = new Map()
          const folders = new Map()

          const header = (session) => (session && session.header) || {}
          const child = (session) => header(session).origin === "subagent"
          // A subagent asks nothing: DeepSeek Harness pins its approvals to "never" and refuses its questions, before any plugin
          // hears of them.
          const owner = (agent) => agent && agent.session && agent.session.id
          const base = (id, session) => ({ session_id: id, cwd: folders.get(id) || header(session).cwd })

          // A report of a session, after the session's reports before it: each runs brim of its own, and one started later could
          // arrive first.
          const queues = new Map()
          const report = (input) => {
            const key = input.session_id
            const next = (queues.get(key) || Promise.resolve()).then(() => hook(input))
            queues.set(key, next)
            void next.then(() => { if (queues.get(key) === next) queues.delete(key) })
            return next
          }

          // A turn no prompt of the user's started (a goal's round, a subagent's result), told once the model is asked: the
          // user's messages of a turn come after its first step started, before the step's request.
          const begun = (id, session) => {
            if (turns.get(id) !== false) return
            turns.set(id, true)
            void report({ ...base(id, session), hook_event_name: "UserPromptSubmit" })
          }

          ctx.on("session/event", (session, event) => {
            try {
              const d = (event && event.data) || {}
              const id = session && session.id
              if (!id) return
              // A subagent's work is told as the call of its parent's that started it.
              if (child(session)) return
              if (event.type === "tool/call") remember(calls, d.callId, { name: d.name, input: parsed(d.arguments) })
              switch (event.type) {
                case "working-directory/change":
                  if (typeof d.cwd === "string") remember(folders, id, d.cwd)
                  break
                case "turn/start":
                  remember(turns, id, false)
                  last.delete(id)
                  break
                case "user/message":
                  if (!d.source || d.source.kind !== "user" || !turns.has(id)) break
                  turns.set(id, true)
                  void report({ ...base(id, session), hook_event_name: "UserPromptSubmit", prompt: words(d.content) })
                  break
                case "request/header":
                case "tool/call":
                  begun(id, session)
                  break
                case "tool/result": {
                  const call = d.message && calls.get(d.message.toolCallId)
                  if (call) void report({ ...base(id, session), hook_event_name: "PostToolUse", tool_name: call.name, tool_input: call.input })
                  break
                }
                case "assistant/message": {
                  begun(id, session)
                  const said = words(d.message && d.message.content)
                  if (said) remember(last, id, said)
                  break
                }
                case "turn/end": {
                  const told = turns.get(id) === true
                  turns.delete(id)
                  const said = last.get(id)
                  last.delete(id)
                  if (!told) break
                  const reason = (d.reason && d.reason.kind) || ""
                  if (reason === "aborted" || reason === "blocked") void report({ ...base(id, session), hook_event_name: "Stop", status: "aborted" })
                  else if (reason === "error") void report({ ...base(id, session), hook_event_name: "Stop", status: "error", last_assistant_message: (d.reason.error && d.reason.error.message) || said })
                  else void report({ ...base(id, session), hook_event_name: "Stop", last_assistant_message: said })
                  break
                }
              }
            } catch {}
          })

          // An approval: answered on the island, or handed to DeepSeek Harness's own card (next) when brim gives no answer.
          ctx.on("approval/request", async (req, next) => {
            let input
            try {
              const agent = req.agent
              const id = owner(agent)
              if (!id) return next()
              const call = req.callId ? calls.get(req.callId) : undefined
              const args = { ...(call ? call.input : {}) }
              if (!args.description && req.reason) args.description = req.reason
              input = { ...base(id, agent.session), hook_event_name: "PermissionRequest", tool_name: call ? call.name : req.toolName, tool_input: args }
            } catch {
              return next()
            }
            const out = await hook(input, req.signal)
            if (req.signal && req.signal.aborted) return "cancelled"
            let behavior
            try { behavior = JSON.parse(out).hookSpecificOutput.decision.behavior } catch {}
            if (behavior === "allow") return "allowed-once"
            if (behavior === "deny") return "rejected"
            try {
              return await next()
            } finally {
              // Answered in DeepSeek Harness: the island stops waiting for it.
              void report({ ...input, hook_event_name: "PostToolUse" })
            }
          }, { prepend: true })

          // Questions: answered on the island, or handed to DeepSeek Harness's own card. A question presented as a plan to review
          // or as a permission (intent) is left to the card, which shows what it is about.
          ctx.on("user-questions/request", async (req, next) => {
            let input
            let items
            try {
              items = Array.isArray(req.questions) ? req.questions : []
              const id = owner(req.agent)
              if (!id || items.length === 0 || items.some((q) => q.intent)) return next()
              input = {
                ...base(id, req.agent.session), hook_event_name: "PreToolUse", tool_name: "AskUserQuestion",
                tool_input: { questions: items.map((q) => ({ question: q.question, header: q.header, options: (q.options || []).map((o) => ({ label: o.label, description: o.description })), multiSelect: q.multiSelect === true })) }
              }
            } catch {
              return next()
            }
            const out = await hook(input, req.signal)
            if (req.signal && req.signal.aborted) throw new Error("The question was withdrawn.")
            let answers
            try { answers = JSON.parse(out).hookSpecificOutput.updatedInput.answers } catch {}
            // brim gives each answer by its question's words: the labels picked, joined by ", ", and words typed.
            const batch = answers && typeof answers === "object" ? items.map((q) => {
              const given = answers[q.question]
              if (typeof given !== "string" || given.length === 0) return null
              const labels = (q.options || []).map((o) => o.label)
              if (labels.includes(given)) return { id: q.id, selected: [given] }
              if (q.multiSelect !== true) return { id: q.id, selected: [], custom: given }
              const parts = given.split(", ")
              const typed = parts.filter((part) => !labels.includes(part)).join(", ")
              return { id: q.id, selected: parts.filter((part) => labels.includes(part)), ...(typed ? { custom: typed } : {}) }
            }) : []
            if (batch.length > 0 && batch.every(Boolean)) return { answers: batch }
            try {
              return await next()
            } finally {
              void report({ ...input, hook_event_name: "PostToolUse" })
            }
          }, { prepend: true })
        }
        """;
}
