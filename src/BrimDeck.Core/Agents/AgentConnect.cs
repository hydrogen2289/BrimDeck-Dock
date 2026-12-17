using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Protocol;

namespace BrimDeck.Core.Agents;

// The texts of the window that teaches how to connect a tool BrimDeck does not list: the hooks to add to a tool whose hooks
// read and answer as Claude Code's do, and the commands a script of the user's runs for any other tool. Every text is made
// for the name the user typed, quoted for where it goes, so that what is copied works when pasted.
public static class AgentConnect
{
    // The hooks of a tool built on Claude Code, as BrimDeck installs them in one it lists (CodeAgent, Qoder): its state, and
    // an approval (PermissionRequest) and a question (AskUserQuestion before it runs) that wait for an answer on the island.
    // The tests hold these to what AgentHarnesses writes for CodeAgent, so the two stay the same.
    public static IReadOnlyList<HookEntry> Hooks { get; } =
    [
        new("SessionStart", null, false), new("UserPromptSubmit", null, false), new("PostToolUse", "*", false), new("Stop", null, false),
        new("Notification", null, false), new("SessionEnd", null, false),
        new("PermissionRequest", "*", true), new("PreToolUse", "AskUserQuestion", true)
    ];

    // How long the tool lets a hook that only reports run, as BrimDeck writes it for a tool that runs every hook in turn.
    public const int ReportTimeoutSeconds = 10;

    // The states a script reports, in the order a session goes through them.
    public static IReadOnlyList<string> States { get; } =
    [
        AgentSessionStates.Started, AgentSessionStates.Working, AgentSessionStates.Approval, AgentSessionStates.Question,
        AgentSessionStates.Done, AgentSessionStates.Idle, AgentSessionStates.Ended
    ];

    // A tool run as one that hands its hooks' command lines to Git Bash, or to PowerShell where Git Bash is missing, as the tools
    // built on Claude Code do: brim is given to it as BrimDeck gives it to those it lists.
    private static readonly AgentHarness Shell = new("connect", "", AgentHookFormats.Claude, () => "", _ => "", _ => [],
        HookFileShape.Nested, HookCommandStyle.Shell, Hooks, Approvals: true, Questions: true, Async: false);

    // The name the texts are made for: what was typed, on one line and trimmed, or the placeholder while nothing is.
    public static string Name(string? typed, string placeholder)
    {
        string name = new string([.. (typed ?? "").Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        return name.Length > 0 ? name : placeholder;
    }

    // brim as the hooks of way one run it: a path with spaces in its short form where the volume keeps short names
    // (AgentHookFiles.Program). Reads the file system; the texts below take its result.
    public static string HookProgram(string brim) => AgentHookFiles.Program(Shell, brim);

    // The command line of the hooks: brim as Git Bash and PowerShell both read a program (forward slashes, quoted only with a
    // space, as AgentHarnesses.CommandLine writes it), then the name for Git Bash.
    public static string HookCommand(string program, string name)
    {
        string path = program.Replace('\\', '/');
        return (path.Contains(' ') ? "\"" + path + "\"" : path) + " hook " + AgentHookFormats.Claude + " --name " + ShellQuote(name);
    }

    // The hooks to add to the tool's settings file, in Claude Code's nesting: {"hooks": {"Event": [{"matcher", "hooks": [...]}]}}.
    public static string HooksJson(string program, string name)
    {
        string command = HookCommand(program, name);
        var events = new JsonObject();
        foreach (var entry in Hooks)
        {
            var group = new JsonObject();
            if (entry.Matcher is not null) group["matcher"] = entry.Matcher;
            group["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command", ["command"] = command,
                ["timeout"] = entry.Waits ? AgentHarnesses.WaitingTimeoutSeconds : ReportTimeoutSeconds
            });
            events[entry.Event] = new JsonArray(group);
        }
        return new JsonObject { ["hooks"] = events }.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    // brim agent report, as a script runs it: session is what the script fills in (shown as a placeholder).
    public static string ReportCommand(string brim, string name, string session, string state)
        => Argument(brim) + " agent report --tool " + Argument(name) + " --session " + session + " --state " + state;

    // brim notify send with two buttons, which waits and prints the key of the one chosen. A name that starts with "-" is given
    // as --source=NAME: after -s it would read as a forgotten value (NotifyCommandLine).
    public static string AskCommand(string brim, string name, string title, string body, string allow, string deny)
        => Argument(brim) + " notify send " + Argument(title) + " -b " + Argument(body) + (name.StartsWith('-') ? " --source=" : " -s ") + Argument(name)
            + " --action " + Pair("allow", allow) + " --action " + Pair("deny", deny) + " --timeout 5m";

    // A button's KEY=LABEL, quoted only when the label needs it.
    private static string Pair(string key, string label) => label.IndexOfAny([' ', '\t', '"', '\\']) < 0 ? key + "=" + label : Argument(key + "=" + label);

    // A value on a command line Git Bash runs, which PowerShell reads the same way where Git Bash is missing: in double quotes
    // while nothing in it is special to either, otherwise in single quotes, inside which Git Bash takes everything as it is (an
    // apostrophe closes them, is escaped, and opens them again).
    public static string ShellQuote(string value)
        => value.IndexOfAny(['"', '\\', '$', '`']) < 0 ? "\"" + value + "\"" : "'" + value.Replace("'", "'\\''") + "'";

    // A value on a Windows command line, as brim.exe takes its arguments apart: always in double quotes, which also keep cmd from
    // reading & | < > in a name without quotes of its own; a quote inside is escaped, and the backslashes before a quote doubled.
    public static string Argument(string value)
    {
        var text = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }
}
