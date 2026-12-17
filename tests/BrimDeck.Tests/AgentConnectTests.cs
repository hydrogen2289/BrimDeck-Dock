using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using BrimDeck.Core.Agents;
using BrimDeck.Protocol;

// The texts of the window that connects a tool BrimDeck does not list (AgentConnect): the hooks are those BrimDeck installs in a
// tool built on Claude Code, and every name, however odd, comes out of the shell or the command line as it was typed.
internal static class AgentConnectTests
{
    private const string Brim = @"C:\Program Files\BrimDeck\brim.exe";

    // Representative escaping classes: spaces & Unicode, quotes & backslashes, trailing backslash, shell metacharacters, leading dash.
    private static readonly string[] Names = ["我的 工具", @"a\\""b", @"C:\tools\", "it's $HOME `x` & | <c>", "-dash"];

    public static void Run(Action<string, bool> check)
    {
        var hooks = JsonNode.Parse(AgentConnect.HooksJson(Brim, "My Agent"))!["hooks"]!;
        check("Connect: generated config waits for permissions/questions and normalizes tool names",
            (int)hooks["PermissionRequest"]![0]!["hooks"]![0]!["timeout"]! == AgentHarnesses.WaitingTimeoutSeconds
            && (string?)hooks["PreToolUse"]![0]!["matcher"] == "AskUserQuestion"
            && AgentConnect.Name("  My Agent \t", "P") == "My Agent" && AgentConnect.Name("   ", "P") == "P"
            && AgentConnect.Name(null, "P") == "P" && AgentConnect.Name("a\nb", "P") == "a b");

        foreach (var name in Names)
        {
            string json = AgentConnect.HooksJson(Brim, name);
            string command = (string)JsonNode.Parse(json)!["hooks"]!["Stop"]![0]!["hooks"]![0]!["command"]!;
            check("Connect: Git Bash reads the hook's name back as typed: " + name, Bash(command) is [_, "hook", "claude", "--name", var said] && said == name);

            var reportArgv = Argv(AgentConnect.ReportCommand(Brim, name, "SESSION", "working"));
            var report = BrimCommandLine.Parse(reportArgv[1..]);
            var ask = BrimCommandLine.Parse(Argv(AgentConnect.AskCommand(Brim, name, "请求运行命令", "npm test", "允许", "拒绝"))[1..]);
            check("Connect: report and ask commands preserve tool name through Win32 argv parsing: " + name,
                reportArgv[0] == Brim && report.Kind == NotifyCommandKind.Send && report.Message is { AppName: var tool, Session: "SESSION", State: "working" } && tool == name.Trim()
                && ask.Kind == NotifyCommandKind.Send && ask.Message is { AppName: var source, Title: "请求运行命令", Body: "npm test", Wait: true, TimeoutMs: 300_000, Actions: [{ Key: "allow" }, { Key: "deny" }] }
                && source == name);
        }

        check("Connect: offered states match AgentSessionStates and parse in agent report",
            AgentConnect.States.Count == AgentSessionStates.All.Count && AgentConnect.States.ToHashSet().SetEquals(AgentSessionStates.All)
            && AgentConnect.States.All(state => BrimCommandLine.Parse(Argv(AgentConnect.ReportCommand(Brim, "X", "1", state))[1..]).Message?.State == state));
    }

    // A Windows command line taken apart as a program's arguments are (CommandLineToArgvW, as .NET does it for brim.exe).
    private static string[] Argv(string line)
    {
        var argv = CommandLineToArgvW("x " + line, out int count);
        try { return [.. Enumerable.Range(1, count - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!)]; }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string line, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    // Words as bash takes a simple command apart: blanks between words, '…' as it is, "…" with \ before " \ $ ` taken away.
    // Only what AgentConnect writes is read; an unquoted $ or ` would not be (and fails the test).
    private static string[] Bash(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool any = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == ' ') { if (any) words.Add(word.ToString()); word.Clear(); any = false; continue; }
            any = true;
            if (c == '\'') { int end = line.IndexOf('\'', i + 1); word.Append(line[(i + 1)..end]); i = end; continue; }
            if (c == '"')
            {
                for (i++; line[i] != '"'; i++)
                {
                    if (line[i] is '$' or '`') return [];
                    if (line[i] == '\\' && line[i + 1] is '"' or '\\' or '$' or '`') i++;
                    word.Append(line[i]);
                }
                continue;
            }
            if (c == '\\') { word.Append(line[++i]); continue; }
            if (c is '$' or '`' or '"') return [];
            word.Append(c);
        }
        if (any) words.Add(word.ToString());
        return [.. words];
    }
}
