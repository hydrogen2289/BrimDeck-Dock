using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// The coding agents' hooks: what "brim hook" makes of each tool's hook input and prints back, the sessions BrimDeck keeps from
// the reports, the hooks written into and taken out of the tools' settings files, and the questions a notice carries.
internal static partial class AgentHookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        Commands(check);
        Plans(check);
        Replies(check);
        Wire(check);
        Sessions(check);
        Settings(check);
        Watched(check);
        ProviderFormats(check);
        HookProgram(check);
        Asks(check);
        Offers(check);
        Transcripts(check);
        check("Catalog: approval and question choices match HoldsApprovals/HoldsQuestions for every harness",
            AgentHarnesses.All.All(tool =>
                tool.Rows.Count(row => row.Approvals == AgentAnswer.Choice) == (tool.HoldsApprovals ? 1 : 0)
                && tool.Rows.Count(row => row.Questions == AgentAnswer.Choice) == (tool.HoldsQuestions ? 1 : 0)));
    }

    // BRIMDECK_HOOK_BRIM, for development: the hooks run the brim.exe it names in place of the one beside BrimDeck.
    private static void HookProgram(Action<string, bool> check)
    {
        const string beside = @"D:\Builds\BrimDeck-a\brim.exe", router = @"C:\Users\me\.local\bin\brim.exe";
        static bool Exists(string path) => path.Equals(router, StringComparison.OrdinalIgnoreCase) || path == @"C:\tools\other.exe" || path == @"C:\tools\brim.exe";
        check("Hook program: uses router when valid (including quoted/normalized) and falls back beside BrimDeck otherwise",
            HookBrim.Choose(beside, null, Exists) == beside && HookBrim.Choose(beside, "  ", Exists) == beside
            && HookBrim.Choose(beside, router, Exists) == router && HookBrim.Choose(beside, " \"" + router + "\" ", Exists) == router
            && HookBrim.Choose(beside, @"C:\tools\x\..\brim.exe", Exists) == @"C:\tools\brim.exe"
            && HookBrim.Choose(beside, @"C:\missing\brim.exe", Exists) == beside && HookBrim.Choose(beside, "brim.exe", Exists) == beside
            && HookBrim.Choose(beside, @"C:\tools\other.exe", Exists) == beside);
    }

    private static AgentHookPlan Kimi(string json) => AgentHook.Plan(AgentHookFormats.Kimi, "kimi", "Kimi Code", Input(json), chinese: true);
    private static AgentHookPlan Trae(string json) => AgentHook.Plan(AgentHookFormats.Trae, "trae", "TRAE", Input(json), chinese: true);

    // Kimi Code and TRAE: approvals and questions are answered in the tool; the hook tells of them and never waits.
    private static void Watched(Action<string, bool> check)
    {
        var approval = Kimi("""{"hook_event_name":"PermissionRequest","session_id":"session_1","cwd":"D:\\w\\app","id":"approval_1","tool_name":"Bash","tool_input":{"command":"npm test"}}""");
        var question = Kimi("""{"hook_event_name":"PreToolUse","session_id":"session_1","tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"Which one?","options":[{"label":"A"}]}]}}""");
        check("Kimi: approval and question notify without waiting, and results match call stamps",
            approval.Ask is null && approval.Report is { State: "approval", AppId: "kimi", Context: "app", Call.Length: 16 }
            && approval.Notice is { Level: "persistent", ReplaceId: "agent:kimi:session_1", Code: "npm test", Category: "warning", Wait: null, Actions: null }
            && Kimi("""{"hook_event_name":"PermissionResult","session_id":"session_1","decision":"approved"}""") is { Report: { State: "working", Call: null }, Notice: null }
            && question is { Ask: null, Report: { State: "question", Call: { } asked }, Notice: { Body: "Which one?", Category: "info", Level: "persistent" } }
            && Kimi("""{"hook_event_name":"PostToolUse","session_id":"session_1","tool_name":"AskUserQuestion","tool_input":{"answers":{"Which one?":"A"},"questions":[{"question":"Which one?","options":[{"label":"A"}]}]}}""").Report?.Call == asked
            && Kimi("""{"hook_event_name":"PostToolUse","session_id":"session_1","tool_name":"Bash"}""").Report?.Call != asked);
        check("Kimi: reads multi-part prompts and distinguishes Stop, StopFailure, Interrupt and SessionEnd",
            Kimi("""{"hook_event_name":"UserPromptSubmit","session_id":"s","prompt":[{"type":"text","text":"fix"},{"type":"image"},{"type":"text","text":"it"}]}""").Report is { State: "working", Title: "fix it" }
            && Kimi("""{"hook_event_name":"Stop","session_id":"s","stop_hook_active":false}""") is { Report.State: "done", Notice.Category: "success" }
            && Kimi("""{"hook_event_name":"StopFailure","session_id":"s","error_message":"quota"}""").Notice is { Category: "error", Body: "quota" }
            && Kimi("""{"hook_event_name":"Interrupt","session_id":"s"}""") is { Report.State: "idle", Notice: null }
            && Kimi("""{"hook_event_name":"SessionEnd","session_id":"s"}""").Report?.State == "ended");

        var waits = Trae("""{"hook_event_name":"Notification","session_id":"t1","workspace_roots":["D:/w/site"],"notification_type":"permission_prompt","message":"Run npm install?"}""");
        check("TRAE: handles approval/question/idle notifications, PostToolUse, and Stop",
            waits is { Ask: null, Report: { State: "approval", Context: "site" }, Notice: { Body: "Run npm install?", Level: "persistent", ReplaceId: "agent:trae:t1" } }
            && Trae("""{"hook_event_name":"Notification","session_id":"t1","notification_type":"ask_user_question"}""").Report?.State == "question"
            && Trae("""{"hook_event_name":"Notification","session_id":"t1","notification_type":"idle_prompt"}""") is { Report.State: "idle", Notice: null }
            && Trae("""{"hook_event_name":"PostToolUse","session_id":"t1","tool_name":"RunCommand"}""") is { Report.State: "working", Notice: null }
            && Trae("""{"hook_event_name":"Stop","session_id":"t1","last_assistant_message":"Done."}""") is { Report: { State: "done", Body: "Done." }, Notice.Body: "Done." });

        var paths = new AgentPaths(@"C:\Users\me", @"C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Local", name => name == "KIMI_CODE_HOME" ? @"D:\kimi" : null);
        var kimi = AgentHarnesses.Find("kimi")!;
        const string brim = @"C:\Program Files\BrimDeck\brim.exe";
        string config = "default_model = \"kimi\"\r\n\r\n[[hooks]]\r\nevent = \"Stop\"\r\ncommand = \"mine.exe\"\r\n\r\n[mcp]\r\nenabled = true\r\n";
        string installed = AgentHarnesses.Installed(kimi, config, brim)!;
        check("Kimi: installs, updates and removes [[hooks]] in config.toml while refusing top-level inline array",
            kimi.SettingsFile(paths) == @"D:\kimi\config.toml" && installed.StartsWith(config.TrimEnd(), StringComparison.Ordinal)
            && installed.Contains("event = \"PreToolUse\"\r\nmatcher = \"^AskUserQuestion$\"") && !installed.Contains("async")
            && AgentHarnesses.State(kimi, installed, brim) == HookState.Installed && AgentHarnesses.Installed(kimi, installed, brim) == installed
            && AgentHarnesses.State(kimi, installed, @"D:\B\brim.exe") == HookState.Outdated
            && AgentHarnesses.Removed(kimi, installed) == config && AgentHarnesses.Removed(kimi, AgentHarnesses.Installed(kimi, null, brim)) == ""
            && AgentHarnesses.Installed(kimi, "hooks = []\n", brim) is null && AgentHarnesses.Installed(kimi, "[plugin]\nhooks = []\n", brim) is not null);

        var trae = AgentHarnesses.Find("trae")!;
        var traeFile = JsonNode.Parse(AgentHarnesses.Installed(trae, null, brim)!)!;
        check("TRAE: writes per-edition hooks.json with version and PowerShell command line",
            trae.SettingsFile(paths) == @"C:\Users\me\.trae\hooks.json" && AgentHarnesses.Find("trae-cn")!.SettingsFile(paths) == @"C:\Users\me\.trae-cn\hooks.json"
            && (int?)traeFile["version"] == 1 && (string?)traeFile["hooks"]!["Notification"]![0]!["hooks"]![0]!["command"] == "& 'C:\\Program Files\\BrimDeck\\brim.exe' hook trae"
            && traeFile["hooks"]!["PreToolUse"] is null && AgentHarnesses.State(trae, traeFile.ToJsonString(), brim) == HookState.Installed
            && AgentHarnesses.CommandLine(AgentHarnesses.Find("trae-cn")!, @"C:\B\brim.exe") == "C:\\B\\brim.exe hook trae --name \"TRAE CN\" --id trae-cn");
    }

    // WorkBuddy and WorkBuddy AI, Command Code, MiMo Code, Cursor dedup, Codex memory filter, OpenCode form.
    private static void ProviderFormats(Action<string, bool> check)
    {
        var paths = new AgentPaths(@"C:\Users\me", @"C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Local", _ => null);
        const string brim = @"C:\B\brim.exe";
        var buddy = AgentHarnesses.Find("workbuddy")!;
        var buddyAi = AgentHarnesses.Find("workbuddy-ai")!;
        var buddyHooks = JsonNode.Parse(AgentHarnesses.Installed(buddy, null, brim)!)!["hooks"]!;
        var buddyAiHooks = JsonNode.Parse(AgentHarnesses.Installed(buddyAi, null, brim)!)!["hooks"]!;
        check("WorkBuddy & WorkBuddy AI: separate settings files, detection and CodeBuddy hook format",
            buddy.SettingsFile(paths) == @"C:\Users\me\.workbuddy\settings.json" && buddyHooks["PreToolUse"] is null && buddyHooks["PermissionRequest"] is not null
            && buddyAi.SettingsFile(paths) == @"C:\Users\me\.workbuddy-ai\settings.json" && buddyAi.Format == AgentHookFormats.CodeBuddy
            && AgentHarnesses.Detected(buddyAi, paths, p => p == @"C:\Users\me\.workbuddy-ai\projects") && !AgentHarnesses.Detected(buddy, paths, p => p == @"C:\Users\me\.workbuddy-ai\projects")
            && (string?)buddyAiHooks["Stop"]![0]!["hooks"]![0]!["command"] == "C:/B/brim.exe hook codebuddy --name \"WorkBuddy AI\" --id workbuddy-ai"
            && AgentHarnesses.State(buddyAi, buddyAiHooks.Root.ToJsonString(), brim) == HookState.Installed);

        var question = AgentHook.Plan(AgentHookFormats.CodeBuddy, "workbuddy-ai", "WorkBuddy AI", Input("""
            {"hook_event_name":"Notification","session_id":"s","notification_type":"permission_prompt","message":"needs your permission to use AskUserQuestion","title":"CodeBuddy Code"}
            """), true);
        var asked = AgentHook.Plan(AgentHookFormats.CodeBuddy, "workbuddy", "WorkBuddy", Input("""
            {"hook_event_name":"PermissionRequest","session_id":"s","tool_name":"Bash","tool_input":{"command":"ls"},"permission_suggestions":[{"rule":{"toolName":"Bash"},"behavior":"allow"}]}
            """), true);
        check("WorkBuddy: handles AskUserQuestion notification, Interrupted Stop, and approval without always-allow",
            question is { Ask: null, Report.State: "question", Notice.Level: "persistent" }
            && AgentHook.Plan(AgentHookFormats.CodeBuddy, "workbuddy-ai", "WorkBuddy AI", Input("""{"hook_event_name":"Notification","session_id":"s","notification_type":"permission_prompt","message":"needs your permission to use Bash"}"""), true) is { Report: null, Notice: null }
            && AgentHook.Plan(AgentHookFormats.CodeBuddy, "workbuddy-ai", "WorkBuddy AI", Input("""{"hook_event_name":"PostToolUse","session_id":"s","tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"Q"}]}}"""), true).Report?.State == "working"
            && AgentHook.Plan(AgentHookFormats.CodeBuddy, "workbuddy", "WorkBuddy", Input("""{"hook_event_name":"Stop","session_id":"s","last_assistant_message":"Interrupted by user"}"""), true) is { Report.State: "idle", Notice: null }
            && asked.Ask is { Wait: true } a && !a.Actions!.Any(x => x.Key == AgentHook.AlwaysAllow)
            && JsonNode.Parse(asked.Reply(Chosen(AgentHook.Allow))!)!["hookSpecificOutput"]!["decision"]!["behavior"]!.ToString() == "allow");

        var command = AgentHarnesses.Find("commandcode")!;
        string mod = AgentHarnesses.Installed(command, null, @"C:\B b\brim.exe")!;
        var mimo = AgentHarnesses.Find("mimo")!;
        string mimoPlugin = AgentHarnesses.Installed(mimo, null, brim)!;
        check("Command Code & MiMo Code: plugin/mod install, state detection, and unreadable protection",
            command.SettingsFile(paths) == @"C:\Users\me\.commandcode\mods\brimdeck.ts"
            && AgentHarnesses.State(command, mod, @"C:\B b\brim.exe") == HookState.Installed && AgentHarnesses.State(command, mod, brim) == HookState.Outdated
            && AgentHarnesses.State(command, "export default () => {}", brim) == HookState.Unreadable && AgentHarnesses.Removed(command, mod) == ""
            && mimo.SettingsFile(paths) == @"C:\Users\me\.config\mimocode\plugins\brimdeck.js" && mimoPlugin.Contains("export const BrimDeck", StringComparison.Ordinal)
            && AgentHarnesses.State(mimo, mimoPlugin, brim) == HookState.Installed
            && mimo.SettingsFile(new AgentPaths(@"C:\Users\me", "", "", name => name == "MIMOCODE_HOME" ? @"D:\mimo" : null)) == @"D:\mimo\config\plugins\brimdeck.js");

        DeepSeekHarness(check, paths, brim);

        check("Cursor: ignores Claude Code hooks when cursor_version is present so sessions report once",
            Claude("""{"hook_event_name":"Stop","session_id":"s1","cursor_version":"3.27.22"}""") is { Report: null, Notice: null }
            && AgentHook.Plan(AgentHookFormats.Cursor, "cursor", "Cursor", Input("""{"hook_event_name":"stop","conversation_id":"c1","status":"completed","cursor_version":"3.27.22"}"""), true).Report?.State == "done");

        check("Codex: filters background memory sessions and classifies apply_patch as file edit",
            AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input("""{"hook_event_name":"SessionStart","session_id":"m","cwd":"C:\\Users\\me\\.codex\\memories","transcript_path":null}"""), true).Report is null
            && AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input("""{"hook_event_name":"SessionStart","session_id":"m","cwd":"C:\\w\\memories","transcript_path":"C:\\r.jsonl"}"""), true).Report?.State == "started"
            && AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input("""{"hook_event_name":"SessionEnd","session_id":"t","cwd":"C:\\w\\app"}"""), true).Report?.State == "ended"
            && AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input("""{"hook_event_name":"PermissionRequest","session_id":"t","tool_name":"apply_patch","tool_input":{"command":"*** Begin Patch"}}"""), true).Ask?.Title == "请求修改文件");
        CodexShellCompletion(check);

        var form = AgentHook.Plan(AgentHookFormats.OpenCode, "opencode", "OpenCode", Input("""{"hook_event_name":"Notification","session_id":"ses_1","notification_type":"ask_user_question","title":"Style","message":"Which style?"}"""), true);
        check("OpenCode: ask_user_question notification reports question without waiting and Claude ignores it",
            form is { Ask: null, Report: { State: "question", Call: null }, Notice: { Title: "Style", Body: "Which style?", Level: "persistent", ReplaceId: "agent:opencode:ses_1" } }
            && Claude("""{"hook_event_name":"Notification","session_id":"s","notification_type":"ask_user_question","message":"Q"}""") is { Report: null, Notice: null }
            && AgentHook.Plan(AgentHookFormats.OpenCode, "opencode", "OpenCode", Input("""{"hook_event_name":"PostToolUse","session_id":"ses_1","tool_name":"session"}"""), true).Report is { State: "working", Call.Length: 16 });
    }

    // DeepSeek Harness: the plugin, the row of its home patch layer that loads it, and both written and taken out together.
    private static void DeepSeekHarness(Action<string, bool> check, AgentPaths paths, string brim)
    {
        var dsh = AgentHarnesses.Find("dsh")!;
        string plugin = AgentHarnesses.Installed(dsh, null, brim)!;
        const string pluginPath = @"C:\Users\me\.dsh\brimdeck.mjs";
        const string user = "# mine\n- id: ui-chat\n  config:\n    transcriptView: standard\n";
        string? registered = DshPlugin.Registered(user, pluginPath);
        check("DeepSeek Harness: plugin speaks Claude Code's hooks under its own name, beside cordis.patch.yml of DSH_HOME",
            dsh.SettingsFile(paths) == pluginPath && dsh.Registration!.File(paths) == @"C:\Users\me\.dsh\cordis.patch.yml"
            && dsh.SettingsFile(new AgentPaths(@"C:\Users\me", "", "", name => name == "DSH_HOME" ? @"D:\dsh" : null)) == @"D:\dsh\brimdeck.mjs"
            && plugin.Contains("[\"hook\", \"claude\", \"--name\", \"DeepSeek Harness\", \"--id\", \"dsh\"]", StringComparison.Ordinal)
            && plugin.Contains("const BRIM = " + JsonSerializer.Serialize(brim), StringComparison.Ordinal)
            && AgentHarnesses.State(dsh, plugin, brim) == HookState.Installed && AgentHarnesses.State(dsh, plugin, @"D:\B\brim.exe") == HookState.Outdated
            && AgentHook.ApprovalHolds(AgentHookFormats.Claude, "dsh") && dsh.HoldsApprovals && dsh.HoldsQuestions);
        check("DeepSeek Harness: its row is added after the user's rows, replaces an empty list, and comes out whole",
            registered is not null && registered == user + "\n" + DshPlugin.PatchMarker + "\n- insert:\n    - id: brimdeck\n      name: 'C:\\Users\\me\\.dsh\\brimdeck.mjs'\n"
            && DshPlugin.RegistrationState(registered, pluginPath) == HookState.Installed && DshPlugin.RegistrationState(registered, @"D:\x.mjs") == HookState.Outdated
            && DshPlugin.RegistrationState(user, pluginPath) == HookState.Missing && DshPlugin.RegistrationState(null, pluginPath) == HookState.Missing
            && DshPlugin.Registered(registered, pluginPath) == registered && DshPlugin.Unregistered(registered) == user && DshPlugin.Unregistered(user) == user
            && DshPlugin.Registered("[]\n", pluginPath) is { } fromEmpty && !fromEmpty.Contains("[]", StringComparison.Ordinal)
            && DshPlugin.Unregistered(DshPlugin.Registered(null, pluginPath)!) == "" && DshPlugin.Unregistered(DshPlugin.Registered("# note\n[]\n", pluginPath)!) == "# note\n[]\n"
            && DshPlugin.Registered("[{id: x}]\n", pluginPath) is null && DshPlugin.Registered(@"C:\it's", @"C:\it's") is null
            && DshPlugin.Registered(null, @"C:\it's\brimdeck.mjs")!.Contains(@"name: 'C:\it''s\brimdeck.mjs'", StringComparison.Ordinal));

        string home = Path.Combine(Path.GetTempPath(), "brimdeck-dsh-" + Guid.NewGuid().ToString("N"));
        try
        {
            var here = new AgentPaths(home, home, home, _ => null);
            string patch = Path.Combine(home, ".dsh", "cordis.patch.yml");
            Directory.CreateDirectory(Path.GetDirectoryName(patch)!);
            File.WriteAllText(patch, user);
            bool installed = AgentHookFiles.Install(dsh, here, brim) is null && File.Exists(dsh.SettingsFile(here)) && AgentHookFiles.State(dsh, here, brim) == HookState.Installed;
            File.WriteAllText(patch, user);
            bool unnamed = AgentHookFiles.State(dsh, here, brim) == HookState.Outdated;
            bool removed = AgentHookFiles.Install(dsh, here, brim) is null && AgentHookFiles.Uninstall(dsh, here) is null
                && File.ReadAllText(patch) == user && !File.Exists(dsh.SettingsFile(here)) && AgentHookFiles.State(dsh, here, brim) == HookState.Missing;
            File.Delete(patch);
            bool created = AgentHookFiles.Install(dsh, here, brim) is null && File.Exists(patch) && AgentHookFiles.Uninstall(dsh, here) is null && !File.Exists(patch);
            check("DeepSeek Harness: installing writes both files, a plugin nothing loads needs updating, and removing restores the file",
                installed && unnamed && removed && created);
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void CodexShellCompletion(Action<string, bool> check)
    {
        const string pending = """{"hook_event_name":"PermissionRequest","session_id":"m","turn_id":"t","agent_id":"agent-a","tool_name":"Bash","tool_input":{"command":"git status","description":"Read repository status"}}""";
        const string completed = """{"hook_event_name":"PostToolUse","session_id":"m","turn_id":"t","agent_id":"agent-a","tool_name":"Bash","tool_use_id":"c1","tool_input":{"command":"git status"}}""";
        static NoticeMessage Report(string json) => AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input(json), false).Report!;
        var shell = new AgentSessions();
        var now = DateTimeOffset.UtcNow;
        shell.Apply(Report(pending), now);
        check("Codex: another command, turn or subagent does not clear a shell approval",
            !shell.Apply(Report(completed.Replace("git status", "git log", StringComparison.Ordinal)), now)
            && !shell.Apply(Report(completed.Replace("\"turn_id\":\"t\"", "\"turn_id\":\"previous\"", StringComparison.Ordinal)), now)
            && !shell.Apply(Report(completed.Replace("agent-a", "agent-b", StringComparison.Ordinal)), now)
            && shell.Find("codex", "m")?.State == AgentState.Approval);
        check("Codex: Bash completion closes the approval when the approval alone carried a description",
            shell.Apply(Report(completed), now) && shell.Find("codex", "m")?.State == AgentState.Working);
    }

    private static JsonElement Input(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }

    private static AgentHookPlan Claude(string json) => AgentHook.Plan(AgentHookFormats.Claude, "claude", "Claude Code", Input(json), chinese: true);

    private static void Commands(Action<string, bool> check)
    {
        check("Hook command: parses format, --name/--id overrides, and refuses invalid flags",
            BrimCommandLine.Parse(["hook", "claude"]) is { Kind: NotifyCommandKind.Hook, Hook: { Format: "claude", Name: "Claude Code", Id: "claude" } }
            && BrimCommandLine.Parse(["hook", "claude", "--name", "Qoder CLI", "--id", "qoder"]) is { Hook: { Format: "claude", Name: "Qoder CLI", Id: "qoder" } }
            && BrimCommandLine.Parse(["hook", "claude", "--name", "My Tool"]).Hook?.Id == "my-tool"
            && BrimCommandLine.Parse(["hook", "vim"]).Kind == NotifyCommandKind.Error && BrimCommandLine.Parse(["hook"]).Kind == NotifyCommandKind.Error
            && BrimCommandLine.Parse(["hook", "codex", "--wait"]).Kind == NotifyCommandKind.Error && BrimCommandLine.Parse(["hook", "codex", "--name"]).Kind == NotifyCommandKind.Error);
        check("Agent report: builds state report and refuses missing fields or unknown states",
            BrimCommandLine.Parse(["agent", "report", "--tool", "My Tool", "--session", "s1", "--state", "Working", "--project", "app"]) is
                { Kind: NotifyCommandKind.Send, Message: { Type: NoticeTypes.Agent, AppName: "My Tool", AppId: "my-tool", Session: "s1", State: "working", Context: "app" } }
            && BrimCommandLine.Parse(["agent", "report", "--tool", "x", "--state", "working"]).Kind == NotifyCommandKind.Error
            && BrimCommandLine.Parse(["agent", "report", "--tool", "x", "--session", "s", "--state", "busy"]).Kind == NotifyCommandKind.Error
            && BrimCommandLine.Parse(["agent", "start"]).Kind == NotifyCommandKind.Error);
        check("Agent icon: report and hook take --icon, and none takes the session's away",
            BrimCommandLine.Parse(["agent", "report", "--tool", "DSH", "--session", "s", "--state", "working", "--icon", @"D:\icons\dsh.png"]).Message is { Icon: @"D:\icons\dsh.png", HideIcon: null }
            && BrimCommandLine.Parse(["agent", "report", "--tool", "DSH", "--session", "s", "--state", "working", "--icon", "None"]).Message is { Icon: null, HideIcon: true }
            && BrimCommandLine.Parse(["agent", "report", "--tool", "DSH", "--session", "s", "--state", "working", "--icon", " "]).Kind == NotifyCommandKind.Error
            && BrimCommandLine.Parse(["hook", "claude", "--name", "DSH", "--icon", @"D:\icons\dsh.png"]).Hook is { Name: "DSH", Id: "dsh", Icon: @"D:\icons\dsh.png" }
            && BrimCommandLine.Parse(["hook", "claude"]).Hook is { Icon: null });
        AgentIconsSent(check);
    }

    // What brim sends of an icon: a picture file as its full path, with every report of a hook and none of its notices; a file
    // BrimDeck would not take not at all, said why, while the report itself still goes.
    private static void AgentIconsSent(Action<string, bool> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "brim-agent-icon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string png = Path.Combine(folder, "dsh.png"), text = Path.Combine(folder, "dsh.txt");
            File.WriteAllBytes(png, [0x89, (byte)'P', (byte)'N', (byte)'G', 0, 0]);
            File.WriteAllText(text, "no picture");
            (int Code, List<NoticeMessage> Sent, string Error) Run(string[] args, string? input = null)
            {
                var sent = new List<NoticeMessage>();
                var sender = new NotifySender("test", message => { lock (sent) sent.Add(message); return Task.FromResult<NoticeMessage?>(NoticeProtocol.Reply(NoticeResults.Accepted)); }, _ => (null, 1, false), "", "")
                {
                    SendWaiting = message => { lock (sent) sent.Add(message); return Task.FromResult<(NoticeMessage?, NoticeMessage?)>((NoticeProtocol.Reply(NoticeResults.Accepted), null)); },
                    Input = () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input ?? "{}"))
                };
                var before = Console.Error;
                var error = new StringWriter();
                Console.SetError(error);
                try { int code = NotifyCli.RunAsync(BrimCommandLine.Parse(args), sender).GetAwaiter().GetResult(); lock (sent) return (code, [.. sent], error.ToString()); }
                finally { Console.SetError(before); }
            }
            string[] Report(string icon) => ["agent", "report", "--tool", "DSH", "--session", "s", "--state", "working", "--icon", icon];
            var good = Run(Report(png));
            var missing = Run(Report(Path.Combine(folder, "gone.png")));
            var other = Run(Report(text));
            check("Agent icon: a report sends a picture file's full path, and leaves out a missing or other file with a warning",
                good is { Code: 0, Error: "" } && good.Sent is [{ Type: NoticeTypes.Agent }] && good.Sent[0].Icon == png
                && missing.Code == 0 && missing.Sent is [{ Icon: null, State: "working" }] && missing.Error.Contains("does not exist", StringComparison.Ordinal)
                && other.Code == 0 && other.Sent is [{ Icon: null }] && other.Error.Contains("PNG", StringComparison.Ordinal));
            string ask = """{"hook_event_name":"PermissionRequest","session_id":"s1","cwd":"D:\\app","tool_name":"Bash","tool_input":{"command":"npm test"}}""";
            var hooked = Run(["hook", "claude", "--name", "DSH", "--icon", png], ask);
            var cleared = Run(["hook", "claude", "--name", "DSH", "--icon", "none"], ask);
            check("Agent icon: a hook puts its icon on every state report and on none of its notices",
                hooked.Sent.Count >= 2 && hooked.Sent.Where(m => m.Type == NoticeTypes.Agent).All(m => m.Icon == png)
                && hooked.Sent.Where(m => m.Type != NoticeTypes.Agent).All(m => m.Icon is null) && hooked.Error.Length == 0
                && cleared.Sent.Where(m => m.Type == NoticeTypes.Agent).All(m => m is { Icon: null, HideIcon: true })
                && cleared.Sent.Where(m => m.Type != NoticeTypes.Agent).All(m => m.HideIcon is null));
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }
    }

    private static void Plans(Action<string, bool> check)
    {
        var stop = Claude("""{"hook_event_name":"Stop","session_id":"s1","cwd":"/home/me/app/","last_assistant_message":"All tests pass."}""");
        check("Hook plan: lifecycle events (start, prompt, stop, stopFailure, idle, end) and missing-field guard",
            Claude("""{"hook_event_name":"SessionStart","session_id":"s1","cwd":"D:\\Projects\\BrimDeck","source":"startup"}""").Report is { Type: NoticeTypes.Agent, State: "started", Session: "s1", AppId: "claude", Context: "BrimDeck" }
            && Claude("""{"hook_event_name":"UserPromptSubmit","session_id":"s1","prompt":"fix\nthe build"}""").Report is { State: "working", Title: "fix the build" }
            && stop is { Report: { State: "done", Body: "All tests pass.", Context: "app" }, Notice: { Category: "success", ReplaceId: "agent-done:claude:s1" }, Ask: null }
            && Claude("""{"hook_event_name":"StopFailure","session_id":"s","error":"rate_limit","last_assistant_message":"Rate limit"}""") is { Report.State: "done", Notice: { Category: "error", Body: "Rate limit" } }
            && Claude("""{"hook_event_name":"Notification","session_id":"s","notification_type":"idle_prompt"}""").Report?.State == "idle"
            && Claude("""{"hook_event_name":"Notification","session_id":"s","notification_type":"permission_prompt"}""").Report is null
            && Claude("""{"hook_event_name":"SessionEnd","session_id":"s1"}""").Report?.State == "ended"
            && Claude("""{"hook_event_name":"Stop"}""").Report is null && Claude("[]").Report is null);

        // CodeAgent: a subagent's tool calls name the subagent as their session; its approval names the parent. Claude Code and
        // Qoder name the parent throughout, with agent_id beside it.
        var codeAgent = (string json) => AgentHook.Plan(AgentHookFormats.Claude, "codeagent", "CodeAgent", Input(json), chinese: true);
        check("Hook plan: a subagent's own calls (session_id == agent_id) are no session; the parent's approval and calls still are",
            codeAgent("""{"hook_event_name":"PostToolUse","session_id":"abae9b0119cdd827f","agent_id":"abae9b0119cdd827f","agent_type":"general-purpose","tool_name":"Bash","tool_input":{"command":"echo ok"}}""") is { Report: null, Notice: null, Ask: null }
            && codeAgent("""{"hook_event_name":"PermissionRequest","session_id":"b64f4af9","agent_id":"abae9b0119cdd827f","tool_name":"Bash","tool_input":{"command":"echo ok"}}""") is { Ask: not null, Report.Session: "b64f4af9" }
            && Claude("""{"hook_event_name":"PostToolUse","session_id":"s1","agent_id":"a61c8c","tool_name":"Bash","tool_input":{"command":"echo ok"}}""").Report is { Session: "s1", State: "working" });

        // Cursor: a subagent's calls name its own conversation, with the parent's as generation_id; the parent's name itself.
        var cursorCall = (string json) => AgentHook.Plan(AgentHookFormats.Cursor, "cursor", "Cursor", Input(json), chinese: true);
        check("Hook plan: a Cursor subagent's calls (generation_id is another conversation) are no session; the parent's still are",
            cursorCall("""{"hook_event_name":"postToolUse","conversation_id":"e6b9","session_id":"e6b9","generation_id":"983e","tool_name":"Shell"}""") is { Report: null, Notice: null, Ask: null }
            && cursorCall("""{"hook_event_name":"postToolUse","conversation_id":"983e","session_id":"983e","generation_id":"983e","tool_name":"Shell"}""").Report is { Session: "983e", State: "working" }
            && cursorCall("""{"hook_event_name":"stop","conversation_id":"983e","session_id":"983e","generation_id":"e7bf","status":"completed"}""").Report is { Session: "983e" });

        // Antigravity: a subagent is a conversation of its own whose rootConversationId names the parent; it shows as a session
        // of its own, its task as its prompt (the user's decision, 2026-12-11).
        check("Hook plan: an Antigravity subagent (rootConversationId is another conversation) is a session of its own with its task",
            Antigravity("""{"hookEventName":"PreInvocation","conversationId":"3838","rootConversationId":"b0fb","lastUserInput":"Run echo D"}""").Report is { Session: "3838", State: "working", Title: "Run echo D" }
            && Antigravity("""{"hookEventName":"Stop","conversationId":"3838","rootConversationId":"b0fb","terminationReason":"NO_TOOL_CALL","fullyIdle":true}""") is { Report.Session: "3838", Quiet: """{"decision":"stop"}""" });

        var approval = Claude("""
            {"hook_event_name":"PermissionRequest","session_id":"s1","cwd":"C:\\x\\app","tool_name":"Bash","tool_input":{"command":"dotnet test","description":"Run the tests"},
            "permission_suggestions":[{"type":"addRules","rules":[{"toolName":"Bash","ruleContent":"dotnet test"}],"behavior":"allow","destination":"localSettings"}]}
            """);
        const string bypassed = """{"hook_event_name":"PermissionRequest","session_id":"s","permission_mode":"bypassPermissions","tool_name":"Bash","tool_input":{"command":"rm -rf D:/w"}}""";
        var codex = AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input("""{"hook_event_name":"PermissionRequest","session_id":"t","tool_name":"Bash","tool_input":{"command":"rm x"},"permission_suggestions":[{}]}"""), chinese: false);
        check("Hook plan: permission approvals build actions, honor bypassPermissions on Claude only, and omit AlwaysAllow on Codex",
            approval.Report?.State == "approval" && approval.Ask is { Wait: true, Code: "dotnet test", Body: "Run the tests", ReplaceId: "agent:claude:s1", Category: "warning" } a
            && a.Actions!.Select(x => x.Key).SequenceEqual([AgentHook.Allow, AgentHook.Deny, AgentHook.AlwaysAllow]) && a.Actions![0].Style == NoticeActionTypes.Primary
            && Claude(bypassed) is { Ask: null, Report: null, Notice: null } && Claude(bypassed.Replace("bypassPermissions", "default")).Ask is { Wait: true }
            && Tool("qoder", bypassed).Ask is { Wait: true }
            && Claude(Asking("PermissionRequest").Replace("\"session_id\":\"s\"", "\"session_id\":\"s\",\"permission_mode\":\"bypassPermissions\"")).Ask is { Questions.Count: 1 }
            && codex.Ask is { Actions: { } ca } && !ca.Any(x => x.Key == AgentHook.AlwaysAllow) && ca[^1].Key == AgentHook.Terminal);

        check("Hook plan: AskUserQuestion routes via PermissionRequest on Claude and PreToolUse on Claude-based tools",
            Claude(Asking("PermissionRequest")) is { Ask: { Wait: true, Holds: null, Questions.Count: 1 }, Report.State: "question" }
            && Claude(Asking("PreToolUse")) is { Ask: null, Report: null }
            && Claude("""{"hook_event_name":"PermissionRequest","session_id":"s","tool_name":"AskUserQuestion","tool_input":{}}""").Ask is null
            && Tool("codeagent", Asking("PreToolUse")).Ask is { Holds: true, Questions.Count: 1 } && Tool("codeagent", Asking("PermissionRequest")).Ask is null
            && Tool("qoder", Asking("PreToolUse")).Ask is { Holds: true } && Tool("qoder-cn", Asking("PermissionRequest")).Ask is { Holds: null, Questions.Count: 1 }
            && Tool("zcode", Asking("PreToolUse")).Ask is { Holds: true } && Tool("zcode", Asking("PermissionRequest")) is { Ask: null, Report: null }
            && Claude("""{"hook_event_name":"PreToolUse","session_id":"s","tool_name":"Bash","tool_input":{"command":"ls"}}""").Report is null);

        var watched = Claude("""{"hook_event_name":"PermissionRequest","session_id":"s","transcript_path":"C:\\t\\s.jsonl","tool_name":"Bash","tool_input":{"command":"npm test"}}""");
        check("Hook plan: Claude attaches transcript watch to approvals; Codex does not",
            Claude("""{"hook_event_name":"UserPromptSubmit","session_id":"s","transcript_path":"C:\\t\\s.jsonl","prompt":"go"}""").Report?.Transcript == @"C:\t\s.jsonl"
            && watched is { Watch: { File: @"C:\t\s.jsonl", Tool: "Bash", Moved.State: "working", Interrupted.State: "idle" } watch, Report.Call: { } waited } && watch.Call == waited
            && AgentHook.Plan(AgentHookFormats.Codex, "codex", "Codex", Input("""{"hook_event_name":"PermissionRequest","session_id":"t","transcript_path":"C:\\t\\r.jsonl","tool_name":"Bash","tool_input":{"command":"ls"}}"""), true) is { Watch: null, Report.Transcript: null });

        var cursor = AgentHook.Plan(AgentHookFormats.Cursor, "cursor", "Cursor", Input("""{"hook_event_name":"stop","conversation_id":"c1","status":"aborted","workspace_roots":["/d/w/site"]}"""), true);
        check("Hook plan: Cursor events map aborted/error/prompt and do not wait on permissionRequest",
            cursor is { Report: { State: "idle", Session: "c1", Context: "site" }, Notice: null }
            && AgentHook.Plan(AgentHookFormats.Cursor, "cursor", "Cursor", Input("""{"hook_event_name":"beforeSubmitPrompt","conversation_id":"c1","prompt":"hi"}"""), true).Report?.State == "working"
            && AgentHook.Plan(AgentHookFormats.Cursor, "cursor", "Cursor", Input("""{"hook_event_name":"stop","conversation_id":"c1","status":"error"}"""), true).Notice?.Category == "error"
            && AgentHook.Plan(AgentHookFormats.Cursor, "cursor", "Cursor", Input("""{"hook_event_name":"permissionRequest","conversation_id":"c1","tool_name":"Shell"}"""), true).Ask is null);
    }

    private static NoticeMessage Chosen(string key) => new() { Type = NoticeTypes.Result, Result = NoticeWaits.Action, ActionKey = key };

    private static void Replies(Action<string, bool> check)
    {
        var approval = Claude("""
            {"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Bash","tool_input":{"command":"dotnet test"},
            "permission_suggestions":[{"type":"addRules","rules":[{"toolName":"Bash","ruleContent":"dotnet test"}],"behavior":"allow","destination":"localSettings"}]}
            """);
        var allow = JsonNode.Parse(approval.Reply(Chosen(AgentHook.Allow))!)!["hookSpecificOutput"]!["decision"]!;
        var deny = JsonNode.Parse(approval.Reply(Chosen(AgentHook.Deny))!)!["hookSpecificOutput"]!["decision"]!;
        var always = JsonNode.Parse(approval.Reply(Chosen(AgentHook.AlwaysAllow))!)!["hookSpecificOutput"]!["decision"]!;
        check("Hook reply: approval wire JSON encodes allow, deny, always-allow, and prints nothing on terminal/dismiss/expire",
            (string?)allow["behavior"] == "allow" && allow["message"] is null
            && (string?)deny["behavior"] == "deny" && ((string?)deny["message"])?.Length > 0
            && (string?)always["behavior"] == "allow" && (string?)always["updatedPermissions"]![0]!["rules"]![0]!["ruleContent"] == "dotnet test"
            && approval.Reply(Chosen(AgentHook.Terminal)) is null && approval.Reply(new() { Type = NoticeTypes.Result, Result = NoticeWaits.Dismissed }) is null
            && approval.Reply(new() { Type = NoticeTypes.Result, Result = NoticeWaits.Expired }) is null && approval.Reply(null) is null);

        const string twoQuestions = """
            {"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"AskUserQuestion","tool_input":{"questions":[
            {"question":"Which framework?","header":"Framework","options":[{"label":"React","description":"Component library"},{"label":"Vue","description":"Progressive"}],"multiSelect":false},
            {"question":"Which checks?","header":"Checks","options":[{"label":"Lint"},{"label":"Tests"},{"label":"Types"}],"multiSelect":true}]}}
            """;
        var question = Claude(twoQuestions);
        var answered = new NoticeMessage
        {
            Type = NoticeTypes.Result, Result = NoticeWaits.Action, ActionKey = "answer",
            Answers = [new() { Id = "0", Text = "Svelte" }, new() { Id = "1", Keys = ["0", "2"] }]
        };
        var reply = JsonNode.Parse(question.Reply(answered)!)!["hookSpecificOutput"]!;
        var before = JsonNode.Parse(Tool("codeagent", twoQuestions.Replace("PermissionRequest", "PreToolUse")).Reply(answered)!)!["hookSpecificOutput"]!;
        check("Hook reply: question answers encode PermissionRequest vs PreToolUse updatedInput and reject incomplete/invalid answers",
            question.Ask is { Wait: true, Questions.Count: 2, Actions: null }
            && Tool("codeagent", Asking("PreToolUse")).Ask is { Holds: true, Actions: [{ Key: AgentHook.Terminal }] }
            && (string?)reply["hookEventName"] == "PermissionRequest" && (string?)reply["decision"]!["behavior"] == "allow"
            && (string?)reply["decision"]!["updatedInput"]!["answers"]!["Which framework?"] == "Svelte"
            && (string?)reply["decision"]!["updatedInput"]!["answers"]!["Which checks?"] == "Lint, Types"
            && (string?)before["hookEventName"] == "PreToolUse" && (string?)before["permissionDecision"] == "allow" && before["decision"] is null
            && (string?)before["updatedInput"]!["answers"]!["Which checks?"] == "Lint, Types"
            && question.Reply(new() { Type = NoticeTypes.Result, Result = NoticeWaits.Action, Answers = [new() { Id = "0", Keys = ["0"] }] }) is null
            && question.Reply(new() { Type = NoticeTypes.Result, Result = NoticeWaits.Action, Answers = [new() { Id = "0", Keys = ["7"] }, new() { Id = "1", Keys = ["0"] }] }) is null);
    }

    private static void Wire(Action<string, bool> check)
    {
        check("Agent wire: validates agent reports and clips questions/options/code/answers to protocol limits",
            NoticeProtocol.Validate(new NoticeMessage { Type = NoticeTypes.Agent, AppId = "x", Session = "s", State = "working" }) is null
            && NoticeProtocol.Validate(new NoticeMessage { Type = NoticeTypes.Agent, AppId = "x", Session = "s", State = "busy" }) == "bad-agent"
            && NoticeProtocol.Validate(new NoticeMessage { Type = NoticeTypes.Agent, Session = "s", State = "working" }) == "bad-agent");
        var many = new NoticeMessage
        {
            Title = "q", Wait = true, Code = new string('c', NoticeProtocol.MaxCode + 50),
            Questions = [.. Enumerable.Range(0, 6).Select(i => new NoticeQuestion { Question = "Q" + i, Options = [.. Enumerable.Range(0, 20).Select(j => new NoticeOption { Label = "o" + j })] })],
            Answers = [new() { Id = "", Text = "x" }, new() { Id = "0", Keys = ["", "1"] }]
        };
        NoticeProtocol.ClipTexts(many);
        var input = NoticeIntake.FromPipe(new NoticeMessage { Title = "Pick", Wait = true, Code = "ls", Questions = [new() { Id = "0", Question = "Which?\u202E", Options = [] }] });
        check("Agent wire: intake clips/cleans awaited questions and drops non-awaited questions",
            many.Questions!.Count == NoticeProtocol.MaxQuestions && many.Questions[0].Options!.Count == NoticeProtocol.MaxOptions
            && many.Code!.Length == NoticeProtocol.MaxCode && many.Answers!.Single() is { Id: "0", Keys: ["1"] }
            && input.Questions.Single() is { Question: "Which?", AllowOther: true, MultiSelect: false } && input.Code == "ls"
            && NoticeIntake.FromPipe(new NoticeMessage { Title = "Pick", Questions = [new() { Question = "Which?" }] }).Questions.Count == 0);
        check("Agent keys: Ask and Harness parse agent keys and reject other keys",
            AgentKeys.Ask(AgentKeys.For("claude", "s:1")) is ("claude", "s:1") && AgentKeys.Ask("agent-done:claude:s") is null && AgentKeys.Ask(null) is null
            && AgentKeys.Harness(AgentKeys.For("qoder", "s:1")) == "qoder" && AgentKeys.Harness(AgentKeysWire.Done("codeagent", "s")) == "codeagent"
            && AgentKeys.Harness("other:qoder:s") is null);
    }

    private static NoticeMessage Marked(NoticeMessage report, string call) { report.Call = call; return report; }

    // A question as a tool's hook gives it, with the event it comes with.
    private static string Asking(string evt)
        => "{\"hook_event_name\":\"" + evt + "\",\"session_id\":\"s\",\"tool_name\":\"AskUserQuestion\",\"tool_input\":{\"questions\":[{\"question\":\"Q?\",\"options\":[{\"label\":\"A\"}]}]}}";

    // A tool that takes Claude Code's hook format under its own id.
    private static AgentHookPlan Tool(string id, string json) => AgentHook.Plan(AgentHookFormats.Claude, id, id, Input(json), chinese: true);

    private static NoticeMessage Report(string state, string session = "s1", string? title = null, string? body = null, string harness = "claude")
        => new() { Type = NoticeTypes.Agent, AppId = harness, AppName = "Claude Code", Session = session, State = state, Context = "app", Title = title, Body = body };

    private static AgentHookPlan Antigravity(string json) => AgentHook.Plan(AgentHookFormats.Antigravity, "antigravity", "Antigravity", Input(json), chinese: true);

    // Antigravity: camelCase input, the user's words with each call of the model, a JSON object printed from every hook.
    private static void AntigravityPlans(Action<string, bool> check)
    {
        var start = Antigravity("""{"hookEventName":"SessionStart","conversationId":"c1","workspacePaths":["C:\\w\\site"],"cwd":"C:\\w\\site"}""");
        var done = Antigravity("""{"hookEventName":"Stop","conversationId":"c1","terminationReason":"NO_TOOL_CALL"}""");
        check("Antigravity: CLI format, SessionStart, PreInvocation and Stop outcomes (upper/lowercase and fullyIdle:false)",
            BrimCommandLine.Parse(["hook", "antigravity"]) is { Hook: { Format: "antigravity", Id: "antigravity" } }
            && start is { Report: { State: "started", Session: "c1", Context: "site", AppId: "antigravity" }, Quiet: "{}" }
            && Antigravity("""{"hookEventName":"PreInvocation","conversationId":"c1","lastUserInput":"fix\nit","invocationNum":2}""").Report is { State: "working", Title: "fix it" }
            && done is { Report.State: "done", Notice.Category: "success", Quiet: """{"decision":"stop"}""" }
            && Antigravity("""{"hookEventName":"Stop","conversationId":"c1","terminationReason":"user_canceled"}""") is { Report.State: "idle", Notice: null }
            && Antigravity("""{"hookEventName":"Stop","conversationId":"c1","terminationReason":"error","error":"quota"}""").Notice is { Category: "error", Body: "quota" }
            && Antigravity("""{"hookEventName":"Stop","conversationId":"c1","terminationReason":"NO_TOOL_CALL","fullyIdle":false}""") is { Report.State: "working", Notice: null, Quiet: """{"decision":"stop"}""" });

        var asking = Antigravity("""
            {"hookEventName":"PreToolUse","conversationId":"c1","cwd":"d:\\w\\site","stepIdx":2,"toolCall":{"args":{"questions":[{"is_multi_select":false,"options":["A","B"],"question":"Which one?"}]},"id":"call_1","name":"ask_question"}}
            """);
        check("Antigravity: ask_question notifies without waiting/output, other tools ignored, and unknown events still emit {}",
            asking is { Ask: null, Quiet: null, Report: { State: "question", Context: "site" }, Notice: { Body: "Which one?", Level: "persistent", ReplaceId: "agent:antigravity:c1" } }
            && Antigravity("""{"hookEventName":"PreToolUse","conversationId":"c1","toolCall":{"args":{"CommandLine":"ls"},"name":"run_command"}}""") is { Report: null, Notice: null, Quiet: null }
            && Antigravity("""{"hookEventName":"PostInvocation","conversationId":"c1"}""") is { Report: null, Ask: null, Quiet: "{}" }
            && Antigravity("""{"x":1}""").Quiet == "{}" && AgentHook.Quiet(AgentHookFormats.Claude, "stop") is null);
    }

    private static void Settings(Action<string, bool> check)
    {
        AntigravityPlans(check);
        var paths0 = new AgentPaths(@"C:\Users\me", @"C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Local", _ => null);

        var agy = AgentHarnesses.Find("antigravity")!;
        var named = JsonNode.Parse(AgentHarnesses.Installed(agy, """{"other":{"Stop":[{"type":"command","command":"x"}]}}""", @"C:\B\brim.exe")!)!;
        var unnamed = JsonNode.Parse(AgentHarnesses.Removed(agy, named.ToJsonString())!)!.AsObject();
        check("Hook settings: Antigravity installs/removes its named hook block with ask_question matcher beside user hooks",
            agy.SettingsFile(paths0) == @"C:\Users\me\.gemini\config\hooks.json" && named["other"] is not null && (bool?)named["brimdeck"]!["enabled"] == true
            && (string?)named["brimdeck"]!["PreToolUse"]![0]!["matcher"] == "ask_question"
            && AgentHarnesses.State(agy, named.ToJsonString(), @"C:\B\brim.exe") == HookState.Installed
            && unnamed.Select(p => p.Key).SequenceEqual(["other"])
            && JsonNode.Parse(AgentHarnesses.Removed(agy, """{"brimdeck":{"Stop":[{"command":"mine.exe"}]}}""")!)!["brimdeck"] is not null);

        var qoder = AgentHarnesses.Find("qoder")!;
        var shell = JsonNode.Parse(AgentHarnesses.Installed(qoder, null, @"C:\B\brim.exe")!)!["hooks"]!;
        check("Hook settings: Claude-based tools use forward-slash command lines and PreToolUse AskUserQuestion matcher",
            (string?)shell["Stop"]![0]!["hooks"]![0]!["command"] == "C:/B/brim.exe hook claude --name Qoder --id qoder" && shell["Stop"]![0]!["hooks"]![0]!["async"] is null
            && shell["PreToolUse"]![0]!["matcher"]!.ToString() == "AskUserQuestion" && qoder.SettingsFile(paths0) == @"C:\Users\me\.qoder\settings.json"
            && AgentHarnesses.CommandLine(AgentHarnesses.Find("qoder-cn")!, @"C:\My Apps\brim.exe") == "\"C:/My Apps/brim.exe\" hook claude --name \"Qoder CN\" --id qoder-cn");

        var zcode = AgentHarnesses.Find("zcode")!;
        var zfile = JsonNode.Parse(AgentHarnesses.Installed(zcode, """{"provider":{"a":1},"model":"m"}""", @"D:\Zcode tools\brim.exe")!)!;
        var zhooks = zfile["hooks"]!;
        var permission = zhooks["events"]!["PermissionRequest"]![0]!["hooks"]![0]!;
        var switchedOff = zfile.DeepClone(); switchedOff["hooks"]!["enabled"] = false;
        var zremoved = JsonNode.Parse(AgentHarnesses.Removed(zcode, zfile.ToJsonString())!)!.AsObject();
        var zkept = JsonNode.Parse(AgentHarnesses.Removed(zcode, AgentHarnesses.Installed(zcode, """{"hooks":{"enabled":true,"events":{"Stop":[{"hooks":[{"type":"command","command":"mine"}]}]}}}""", "brim.exe"))!)!;
        check("Hook settings: ZCode installs/updates/removes process hooks under hooks.events while preserving user config",
            zcode.SettingsFile(paths0) == @"C:\Users\me\.zcode\cli\config.json" && (bool?)zhooks["enabled"] == true
            && (string?)permission["type"] == "process" && (string?)permission["command"] == @"D:\Zcode tools\brim.exe"
            && (int?)permission["timeoutMs"] == AgentHarnesses.WaitingTimeoutSeconds * 1000
            && zhooks["events"]!.AsObject().All(p => p.Key is "SessionStart" or "UserPromptSubmit" or "PreToolUse" or "PermissionRequest" or "PostToolUse" or "PostToolUseFailure" or "Stop")
            && AgentHarnesses.State(zcode, zfile.ToJsonString(), @"D:\Zcode tools\brim.exe") == HookState.Installed
            && AgentHarnesses.State(zcode, switchedOff.ToJsonString(), @"D:\Zcode tools\brim.exe") == HookState.Outdated
            && zremoved.Select(p => p.Key).Order().SequenceEqual(["model", "provider"])
            && (string?)zkept["hooks"]!["events"]!["Stop"]![0]!["hooks"]![0]!["command"] == "mine");

        var opencode = AgentHarnesses.Find("opencode")!;
        var plugin = AgentHarnesses.Installed(opencode, null, @"C:\B b\brim.exe")!;
        var openApproval = AgentHook.Plan(AgentHookFormats.OpenCode, "opencode", "OpenCode", Input("""{"hook_event_name":"PermissionRequest","session_id":"ses_1","cwd":"C:/w/app","tool_name":"bash","tool_input":{"command":"git push"},"permission_suggestions":["git push *"]}"""), true);
        var openQuestion = AgentHook.Plan(AgentHookFormats.OpenCode, "opencode", "OpenCode", Input("""
            {"hook_event_name":"PreToolUse","session_id":"ses_1","tool_name":"AskUserQuestion","tool_input":{"questions":[
            {"question":"Which?","header":"Pick","options":[{"label":"A"},{"label":"B"}],"multiSelect":true},{"question":"Name?","header":"Name","options":[]}]}}
            """), true);
        check("OpenCode: plugin lifecycle protects foreign files, and approval/question replies match OpenCode wire JSON",
            opencode.SettingsFile(paths0) == @"C:\Users\me\.config\opencode\plugins\brimdeck.js" && plugin.Contains("export default", StringComparison.Ordinal)
            && AgentHarnesses.State(opencode, plugin, @"C:\B b\brim.exe") == HookState.Installed && AgentHarnesses.State(opencode, plugin, @"D:\brim.exe") == HookState.Outdated
            && AgentHarnesses.State(opencode, "export const Mine = 1", "b") == HookState.Unreadable && AgentHarnesses.Installed(opencode, "export const Mine = 1", "b") is null
            && AgentHarnesses.Removed(opencode, "export const Mine = 1") is null && AgentHarnesses.Removed(opencode, plugin) == ""
            && openApproval.Reply(Chosen(AgentHook.Allow)) == """{"reply":"once"}""" && openApproval.Reply(Chosen(AgentHook.AlwaysAllow)) == """{"reply":"always"}"""
            && openApproval.Reply(Chosen(AgentHook.Deny)) == """{"reply":"reject"}""" && openApproval.Reply(Chosen(AgentHook.Terminal)) is null
            && openQuestion.Reply(new() { Type = NoticeTypes.Result, Result = NoticeWaits.Action, Answers = [new() { Id = "0", Keys = ["1"], Text = "C" }, new() { Id = "1", Text = "Ada" }] }) == """{"answers":[["B","C"],["Ada"]]}""");

        var claude = AgentHarnesses.Find("claude")!;
        var cursor = AgentHarnesses.Find("cursor")!;
        var codex = AgentHarnesses.Find("codex")!;
        const string brim = @"C:\Program Files\BrimDeck\brim.exe";
        string existing = """
            {
              "respectGitignore": true,
              "hooks": {
                "PreToolUse": [ { "matcher": "*", "hooks": [ { "type": "command", "command": "C:/x/git-ai.exe checkpoint claude --hook-input stdin" } ] } ]
              }
            }
            """;
        var installed = AgentHarnesses.Installed(claude, existing, brim)!;
        var root = JsonNode.Parse(installed)!;
        var removed = JsonNode.Parse(AgentHarnesses.Removed(claude, installed)!)!;
        check("Hook settings: Claude installs/updates/removes cleanly preserving user hooks and rejects unreadable JSON",
            (bool?)root["respectGitignore"] == true && (string?)root["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"] == "C:/x/git-ai.exe checkpoint claude --hook-input stdin"
            && (int?)root["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["timeout"] == AgentHarnesses.WaitingTimeoutSeconds
            && (bool?)root["hooks"]!["Stop"]![0]!["hooks"]![0]!["async"] == true
            && AgentHarnesses.State(claude, installed, brim) == HookState.Installed && AgentHarnesses.Installed(claude, installed, brim) == installed
            && AgentHarnesses.State(claude, installed, @"D:\BrimDeck\brim.exe") == HookState.Outdated
            && JsonNode.Parse(AgentHarnesses.Installed(claude, installed, @"D:\BrimDeck\brim.exe")!)!["hooks"]!["Stop"]!.AsArray().Count == 1
            && removed["hooks"]!.AsObject().Select(p => p.Key).SequenceEqual(["PreToolUse"]) && (bool?)removed["respectGitignore"] == true
            && AgentHarnesses.Installed(claude, "{ not json", brim) is null && AgentHarnesses.State(claude, "{ not json", brim) == HookState.Unreadable);

        var flat = JsonNode.Parse(AgentHarnesses.Installed(cursor, """{"hooks":{"postToolUse":[{"command":"C:\\x\\git-ai.exe checkpoint cursor --hook-input stdin"}]},"version":1}""", brim)!)!;
        var codexHooks = JsonNode.Parse(AgentHarnesses.Installed(codex, null, brim)!)!["hooks"]!;
        JsonNode CodexHandler(string name) => codexHooks[name]![0]!["hooks"]![0]!;
        // Regression d15342d8: Codex SessionEnd must run synchronously with <=3s timeout, Interrupt async <=3s.
        check("Hook settings: Cursor flat list and Codex hook schema/timeouts (d15342d8) match each tool's contract",
            (int?)flat["version"] == 1 && flat["hooks"]!["postToolUse"]!.AsArray().Count == 2
            && (string?)flat["hooks"]!["stop"]![0]!["command"] == "& 'C:\\Program Files\\BrimDeck\\brim.exe' hook cursor"
            && (string?)codexHooks["PermissionRequest"]![0]!["hooks"]![0]!["command"] == "& 'C:\\Program Files\\BrimDeck\\brim.exe' hook codex"
            && (string?)codexHooks["PreToolUse"]![0]!["matcher"] == "request_user_input"
            && CodexHandler("SessionEnd")["async"] is null && (int?)CodexHandler("SessionEnd")["timeout"] == 3
            && (bool?)CodexHandler("Interrupt")["async"] == true && (int?)CodexHandler("Interrupt")["timeout"] == 3
            && (bool?)CodexHandler("Stop")["async"] == true && (int?)CodexHandler("Stop")["timeout"] == 10
            && CodexHandler("PermissionRequest")["async"] is null && (int?)CodexHandler("PermissionRequest")["timeout"] == AgentHarnesses.WaitingTimeoutSeconds);

        var paths = new AgentPaths(@"C:\Users\me", @"C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Local", name => name == "CODEX_HOME" ? @"D:\codex" : null);
        check("Hook settings: Ours identifies only BrimDeck hooks and paths follow environment overrides",
            AgentHarnesses.Ours(JsonNode.Parse("""{"command":"C:\\B\\brim.exe","args":["hook","claude"]}"""))
            && AgentHarnesses.Ours(JsonNode.Parse("""{"command":"& 'C:\\B b\\brim.exe' hook cursor"}"""))
            && !AgentHarnesses.Ours(JsonNode.Parse("""{"command":"C:\\B\\brim.exe","args":["notify","send"]}"""))
            && !AgentHarnesses.Ours(JsonNode.Parse("""{"command":"brim-helper.exe hook"}"""))
            && claude.SettingsFile(paths) == @"C:\Users\me\.claude\settings.json" && codex.SettingsFile(paths) == @"D:\codex\hooks.json"
            && AgentHarnesses.Detected(cursor, paths, p => p == @"C:\Users\me\AppData\Local\Programs\cursor\Cursor.exe")
            && !AgentHarnesses.Detected(cursor, paths, p => p == @"C:\Users\me\.cursor"));
    }
}
