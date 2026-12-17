using System.Text.Json;

namespace BrimDeck.Core.Agents;

// The plugin BrimDeck writes into OpenCode's plugin folder (%USERPROFILE%\.config\opencode\plugins\brimdeck.js), where OpenCode
// loads every plugin by itself. OpenCode has no command hooks: the plugin hears its events and hands each one to "brim hook
// opencode" in Claude Code's words; an answer chosen in BrimDeck comes back on brim's output, and the plugin gives it to OpenCode.
// OpenCode's own prompt stays open meanwhile, so nothing waits for BrimDeck, and the first answer counts; one given in OpenCode
// ends brim's wait, which closes the notice.
//
// The two generations of OpenCode load different things from the one file:
// - OpenCode 2.x reads the default export's id and setup (a plain object: a function is refused). setup subscribes to the
//   events (session.execution.*, session.tool.success, permission.asked, permission.replied) and answers an approval with
//   ctx.permission.reply. A question is a form there (form.created), which a plugin cannot answer: the island tells of it,
//   and it is answered in OpenCode (form.replied).
// - OpenCode 1.x (1.18.29 and later read the default export's server; MiMo Code, built on 1.x, calls a named export) gets the
//   event hook: session.status, session.idle, permission.asked and question.asked, answered through the plugin's client
//   (POST /permission/{id}/reply, /question/{id}/reply). A turn the user stopped (session.error with MessageAbortedError) or
//   ended by refusing an approval goes idle like a finished one, up to three times over: it is told as stopped, once.
//
// A report that the session works carries a tool's name only to mark it as another call than the one an approval waits on
// (AgentSessions): the tools' "busy" and "tool finished" come within milliseconds of an approval's request, by another process,
// and would otherwise end the wait when they arrive after it. The approval's own answer in the tool ends brim (settle).
public static class OpenCodePlugin
{
    public const string FileName = "brimdeck.js";
    // The first line of the file: how BrimDeck knows the file is its own, to update or delete it.
    public const string Marker = "// BrimDeck plugin for OpenCode";

    // OpenCode's own plugin, for both generations.
    public static readonly AgentPlugin Plugin = new(Marker, Text);
    // MiMo Code's: the same events and routes as OpenCode 1.x, under its own name.
    public static readonly AgentPlugin MiMo = new(Marker, brim => Build(brim, ["hook", "opencode", "--name", "MiMo Code", "--id", "mimo"], "export const BrimDeck = legacy"));

    public static string Text(string brim) => Build(brim, ["hook", "opencode"], "export default { id: \"brimdeck\", setup, server: legacy }");

    public static bool Ours(string? text) => Plugin.Ours(text);

    private static string Build(string brim, string[] arguments, string exports)
        => Marker + "\n" + Template.Replace("__BRIM__", JsonSerializer.Serialize(brim)).Replace("__ARGS__", JsonSerializer.Serialize(arguments)).Replace("__EXPORTS__", exports).ReplaceLineEndings("\n");

    private const string Template = """
        // Written by BrimDeck (Settings › Notices › AI coding tools); removing the hooks there deletes this file.
        // Shows the tool's sessions on the BrimDeck island, and lets approvals and questions be answered there.
        import { spawn } from "node:child_process"

        const BRIM = __BRIM__
        const ARGS = __ARGS__

        // Hands one event to brim and gives back what it prints. started(child) hears the process while it waits for an answer.
        function hook(input, started) {
          return new Promise((resolve) => {
            let out = ""
            let child
            try {
              child = spawn(BRIM, ARGS, { windowsHide: true, stdio: ["pipe", "pipe", "ignore"] })
            } catch {
              resolve("")
              return
            }
            child.stdout.on("data", (data) => { out += data })
            child.on("error", () => resolve(""))
            child.on("close", () => resolve(out))
            child.stdin.on("error", () => {})
            child.stdin.end(JSON.stringify(input))
            if (started) started(child)
          })
        }

        // A report of a session, after the session's reports before it: each runs brim of its own, and one started later could
        // arrive first (a run's "busy" before its prompt, which would open a turn with no prompt).
        const queues = new Map()
        const report = (input) => {
          const key = input.session_id
          const next = (queues.get(key) || Promise.resolve()).then(() => hook(input))
          queues.set(key, next)
          void next.then(() => { if (queues.get(key) === next) queues.delete(key) })
          return next
        }

        // What a permission is for, in the words of Claude Code's tools.
        const toolInput = (permission, patterns) => {
          const words = (patterns || []).join(" ")
          if (permission === "bash" || permission === "shell") return { command: words }
          if (permission === "edit" || permission === "write") return { file_path: words }
          if (permission === "webfetch") return { url: words }
          return { patterns: patterns || [] }
        }

        // The approvals and questions brim waits on, by their request's id.
        const waiting = new Map()

        const ask = async (id, input, answer) => {
          const out = await hook(input, (child) => waiting.set(id, child))
          waiting.delete(id)
          let reply
          try { reply = JSON.parse(out) } catch { return }
          try { await answer(reply) } catch {}
        }

        // Answered in the tool itself: brim stops waiting, and BrimDeck closes the notice.
        const settle = (id) => {
          const child = waiting.get(id)
          if (!child) return
          waiting.delete(id)
          try { child.kill() } catch {}
        }

        // Approvals not yet handed to the island, by their request's id: the timer that hands each over. OpenCode asks even
        // where it answers itself, and replies "once" a moment later: run with --dangerously-skip-permissions about 0.2 s
        // later (1.14.51), with the desktop app's auto-accept up to 1.3 s later (2.5.1, 2026-12-11). The island is told only
        // of an approval still open after HOLD_MS.
        const held = new Map()
        const HOLD_MS = 2000
        const hold = (id, start) => held.set(id, setTimeout(() => { held.delete(id); start() }, HOLD_MS))
        const release = (id) => {
          if (held.has(id)) { clearTimeout(held.get(id)); held.delete(id) }
          settle(id)
        }

        // A subagent's task is its first prompt; 2.x opens it with a line of its own, which is left out.
        const task = (text) => String(text || "").replace(/^You are a subagent spawned by another session\.\r?\n/, "").trim()

        // A report that the session is alive, marked as no call an approval could wait on.
        const alive = { hook_event_name: "PostToolUse", tool_name: "session" }

        // OpenCode 1.x and MiMo Code.
        const legacy = async (ctx) => {
          const directory = ctx.directory
          // Sessions whose turn the user stopped, or ended by refusing an approval: their next idle is no finished turn.
          const stopped = new Set()
          // Sessions told idle since they last worked: the tool says it up to three times for one turn.
          const idle = new Set()
          // The user's messages not yet told, by their id; the prompt of each is its first text that is no tool's own
          // (synthetic). 1.x tells no prompt otherwise: a message comes before the session goes busy.
          const asked = new Set()
          const told = new Set()

          // Posts an answer to the tool's server: with the plugin's own client where it has one, else to the server's address.
          const post = async (url, requestID, body) => {
            const client = ctx.client && ctx.client._client
            try {
              if (client && client.post) {
                await client.post({ url, path: { requestID }, query: { directory }, body, headers: { "Content-Type": "application/json" } })
                return
              }
            } catch {}
            try {
              const target = new URL(url.replace("{requestID}", encodeURIComponent(requestID)), ctx.serverUrl)
              target.searchParams.set("directory", directory)
              await fetch(target, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
            } catch {}
          }

          return {
            event: async ({ event }) => {
              const p = (event && event.properties) || {}
              const base = { session_id: p.sessionID, cwd: directory }
              switch (event && event.type) {
                case "message.updated":
                  if (p.info && p.info.role === "user" && p.info.id && !told.has(p.info.id)) asked.add(p.info.id)
                  break
                case "message.part.updated": {
                  const part = p.part || {}
                  if (part.type !== "text" || part.synthetic || !asked.has(part.messageID) || !String(part.text || "").trim()) break
                  asked.delete(part.messageID)
                  told.add(part.messageID)
                  if (told.size > 500) told.delete(told.values().next().value)
                  void report({ session_id: part.sessionID, cwd: directory, hook_event_name: "UserPromptSubmit", prompt: task(part.text) })
                  break
                }
                case "session.status":
                  if (p.status && p.status.type === "busy") {
                    idle.delete(p.sessionID)
                    void report({ ...base, ...alive })
                  }
                  break
                case "session.error":
                  if (p.error && p.error.name === "MessageAbortedError") stopped.add(p.sessionID)
                  break
                case "session.idle":
                  if (idle.has(p.sessionID)) break
                  idle.add(p.sessionID)
                  void report({ ...base, hook_event_name: "Stop", status: stopped.delete(p.sessionID) ? "aborted" : undefined })
                  break
                case "permission.asked":
                  idle.delete(p.sessionID)
                  hold(p.id, () => void ask(p.id, {
                    ...base, hook_event_name: "PermissionRequest", tool_name: p.permission, tool_input: toolInput(p.permission, p.patterns),
                    permission_suggestions: (p.always || []).length > 0 ? p.always : undefined
                  }, (reply) => reply.reply && post("/permission/{requestID}/reply", p.id, { reply: reply.reply })))
                  break
                case "question.asked":
                  idle.delete(p.sessionID)
                  void ask(p.id, {
                    ...base, hook_event_name: "PreToolUse", tool_name: "AskUserQuestion",
                    tool_input: { questions: (p.questions || []).map((q) => ({ question: q.question, header: q.header, options: q.options || [], multiSelect: q.multiple === true })) }
                  }, (reply) => reply.answers && post("/question/{requestID}/reply", p.id, { answers: reply.answers }))
                  break
                case "permission.replied":
                  if (p.reply === "reject") stopped.add(p.sessionID)
                  release(p.requestID)
                  break
                case "question.replied":
                case "question.rejected":
                  settle(p.requestID)
                  break
              }
            }
          }
        }

        // OpenCode 2.x.
        const setup = (ctx) => {
          const controller = new AbortController()
          const here = ctx.location && ctx.location.directory

          // The prompt of each session's next run, by the session: it comes in the session's inbox just before the run starts.
          const prompts = new Map()

          const handle = (event) => {
            const d = event.data || {}
            const form = event.type === "form.created" ? d.form : undefined
            const sessionID = form ? form.sessionID : d.sessionID
            if (!sessionID) return
            const base = { session_id: sessionID, cwd: (event.location && event.location.directory) || here }
            switch (event.type) {
              case "session.inbox.enqueued":
                if (d.item && d.item.type === "user" && d.item.payload && String(d.item.payload.text || "").trim()) prompts.set(sessionID, task(d.item.payload.text))
                break
              case "session.execution.started":
                void report({ ...base, hook_event_name: "UserPromptSubmit", prompt: prompts.get(sessionID) })
                prompts.delete(sessionID)
                break
              case "session.execution.succeeded":
                void report({ ...base, hook_event_name: "Stop" })
                break
              case "session.execution.failed":
                void report({ ...base, hook_event_name: "Stop", status: "error" })
                break
              case "session.execution.interrupted":
                void report({ ...base, hook_event_name: "Stop", status: "aborted" })
                break
              case "permission.asked":
                hold(d.id, () => void ask(d.id, {
                  ...base, hook_event_name: "PermissionRequest", tool_name: d.action, tool_input: toolInput(d.action, d.resources),
                  permission_suggestions: (d.save || []).length > 0 ? d.save : undefined
                }, (reply) => reply.reply && ctx.permission.reply({ sessionID: d.sessionID, requestID: d.id, decision: reply.reply })))
                break
              case "permission.replied":
                release(d.requestID)
                break
              case "session.tool.success":
                void report({ ...base, ...alive })
                break
              case "form.created": {
                // A question: the first one's title and words are told; it is answered in OpenCode.
                if (!form.metadata || form.metadata.kind !== "question") break
                const field = (form.fields || [])[0] || {}
                void report({ ...base, hook_event_name: "Notification", notification_type: "ask_user_question", title: field.title, message: field.description || field.title })
                break
              }
              case "form.replied":
                void report({ ...base, hook_event_name: "PostToolUse" })
                break
            }
          }

          void (async () => {
            try {
              for await (const event of ctx.event.subscribe({ signal: controller.signal })) {
                try { handle(event) } catch {}
              }
            } catch {}
          })()
          return () => controller.abort()
        }

        __EXPORTS__
        """;
}
