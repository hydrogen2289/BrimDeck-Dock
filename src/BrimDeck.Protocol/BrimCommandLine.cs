namespace BrimDeck.Protocol;

// brim's command line: "brim <object> <action>". Notices are one group of commands; settings and the island's place come
// later as groups of their own. The first word is always a command, never a title (brim-notify took any other first word
// as one, so a notice titled "status" could not be sent). The options are brim-notify's (NotifyCommandLine.ParseOptions).
public static class BrimCommandLine
{
    // The name a notice comes from when neither -s nor BRIM_SOURCE gives one.
    public const string DefaultSource = "brim";
    // The environment variable that names the source for every notice a script or a hook sends.
    public const string SourceVariable = "BRIM_SOURCE";

    public static readonly string Usage = """
        brim notify send TITLE [BODY] [options]   Show a notice in BrimDeck, or update one
        brim notify close KEY                     Close the notice sent with -k KEY
        brim notify list [--json] [-s SOURCE]     List the notices on the notices page, with their ids
        brim notify remove KEY                    Remove the notice sent with -k KEY from the notices page
        brim notify close|remove --notice ID      Close or remove a notice by the id list gives
        brim run [options] -- PROGRAM ...         Run a program, then show its result
        brim timer start DURATION [TITLE]         Count down (25m, 1h30m, 90s), then remind
        brim timer start --at TIME [TITLE]        Count down to a time (15:30)
        brim timer stop KEY                       Cancel a countdown
        brim stopwatch start [TITLE]              Show the time elapsed since now
        brim stopwatch stop KEY                   Stop a stopwatch
        brim event add TITLE --at TIME            An event; reminds before it starts
        brim event remove KEY                     Cancel an event
        brim status [--json]                      Check that BrimDeck is running and receives notices
        brim hook FORMAT [--name N] [--id ID] [--icon PATH]
                                                  What a coding agent's hook runs (claude, codex, cursor, ...); reads its input
                                                  on standard input, and prints an approval or an answer chosen in BrimDeck
        brim agent report --tool NAME --session ID --state STATE [--project P] [--title T] [--message M] [--icon PATH]
                                                  Report a coding agent's state: started, working, approval, question,
                                                  done, idle or ended. --icon: a local PNG, ICO, JPEG or BMP file the
                                                  session shows; "none" takes it away

        Options of notify send:
          -b, --body TEXT        Body text
          -s, --source NAME      Name the notice comes from (default: $BRIM_SOURCE, then brim)
              --context TEXT     A second line beside the source: a project, a branch, a session
          -l, --level LEVEL      silent, plain, flash or persistent (or 0 to 3). BrimDeck's rules for the source come first
          -c, --category KIND    message, task, success, warning, error or info
              --glow COLOR       #RRGGBB: the backlight of a persistent notice
              --slot PLACE       Where a plain notice shows: island, usage, music, monitor, clock, transfer or devices
              --align SIDE       left, center or right: where the words sit on the island
          -i, --icon PATH        Local icon file; "none" shows no icon
              --image PATH       A picture in the icon's place (an avatar)
          -k, --key KEY          Update the earlier notice sent with the same key; close KEY closes it
              --id ID            Message id; a retry with the same id is shown once
              --progress N       Task progress, 0 to 100
              --action KEY=LABEL A button; brim waits and prints the key of the one chosen
              --copy LABEL=TEXT  A button that copies TEXT
              --open LABEL=URL   A button that opens a web address, a local file or app:<application id>
              --wait             Wait until the notice is answered, dismissed or runs out of time
              --timeout DURATION How long a persistent notice stays at most (default 3m, up to 30m)
              --no-history       Only show it on the island; do not list it among the recent notices
              --json FILE        Read the whole message as JSON from a file, or from standard input with "-"

        Without "Let brim list and remove all notices" in BrimDeck's settings (Notices › Apps › Compatibility), list and
        remove reach only the notices of brim and other programs. With it, they reach every notice, and remove also takes a
        Windows notice out of Windows' notification center.

        Options of timer, stopwatch and event:
              --at TIME          When: 15:30, YYYY-MM-DD 15:30, or ISO 8601 with offset
              --in DURATION      When, from now: 25m, 1h30m, 90s
              --ends TIME        An event's end
              --remind DURATION  How long before an event's start to remind (default 0)

          -h, --help             Show this help
              --version          Show the version

        Exit codes: 0 delivered (with --wait: a button was chosen), 1 usage error, 2 refused by BrimDeck,
        3 BrimDeck is not running or did not answer, 4 dismissed without a choice, 5 ran out of time.
        "run" exits with the program's own code.
        """.ReplaceLineEndings();

    // source: the value of BRIM_SOURCE, or null.
    public static NotifyCommand Parse(IReadOnlyList<string> args, string? source = null)
    {
        if (args.Count == 0) return new(NotifyCommandKind.Help);
        source = string.IsNullOrWhiteSpace(source) ? DefaultSource : source.Trim();
        string? verb = args.Count > 1 ? args[1] : null;
        switch (args[0])
        {
            case "-h" or "--help" or "help": return new(NotifyCommandKind.Help);
            case "--version" or "version": return new(NotifyCommandKind.Version);
            case "--stdio": return args.Count == 1 ? new(NotifyCommandKind.Stdio) : Fail("--stdio takes no arguments");
            case "status":
                return args.Count == 1 ? new(NotifyCommandKind.Status)
                    : args is [_, "--json"] ? new(NotifyCommandKind.Status, JsonOutput: true)
                    : Fail("status takes only --json");
            case "run": return NotifyCommandLine.ParseOptions(NotifyCommandKind.Run, null, args, 1, source, "brim run");
            case "notify":
                return verb switch
                {
                    "send" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, null, args, 2, source, "brim notify send"),
                    "close" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, "close", args, 2, source, "brim notify close"),
                    "remove" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, "remove", args, 2, source, "brim notify remove"),
                    "list" => List(args),
                    _ => Fail(verb is null or "-h" or "--help" ? "notify takes send, close, list or remove: brim notify send ..."
                        : $"unknown command: notify {verb} (notify takes send, close, list or remove)")
                };
            case "timer":
                return verb switch
                {
                    "start" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, NoticeTimes.Countdown, args, 2, source, "brim timer start"),
                    "stop" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, "stop", args, 2, source, "brim timer stop"),
                    _ => Verbs("timer", verb, "start", "stop")
                };
            case "stopwatch":
                return verb switch
                {
                    "start" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, NoticeTimes.Stopwatch, args, 2, source, "brim stopwatch start"),
                    "stop" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, "stop", args, 2, source, "brim stopwatch stop"),
                    _ => Verbs("stopwatch", verb, "start", "stop")
                };
            case "event":
                return verb switch
                {
                    "add" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, NoticeTimes.Event, args, 2, source, "brim event add"),
                    "remove" => NotifyCommandLine.ParseOptions(NotifyCommandKind.Send, "stop", args, 2, source, "brim event remove"),
                    _ => Verbs("event", verb, "add", "remove")
                };
            case "hook": return Hook(args);
            case "agent": return verb == "report" ? AgentReport(args) : Fail(verb is null or "-h" or "--help" ? "agent takes report: brim agent report --tool NAME --session ID --state STATE" : "unknown command: agent " + verb + " (agent takes report)");
            default: return Fail("unknown command: " + args[0]);
        }
    }

    // brim hook FORMAT [--name NAME] [--id ID] [--icon PATH]: what a coding agent's hook runs; its input comes on standard input.
    // The icon goes with every message the hook sends (AgentHookCommand.Icon).
    private static NotifyCommand Hook(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[1] is "-h" or "--help") return Fail("hook takes a format: brim hook " + string.Join('|', AgentHookFormats.All.Order()) + " [--name NAME] [--id ID] [--icon PATH]");
        string format = args[1].Trim().ToLowerInvariant();
        if (!AgentHookFormats.All.Contains(format)) return Fail("unknown hook format: " + args[1] + " (" + string.Join(", ", AgentHookFormats.All.Order()) + ")");
        string? name = null, id = null, icon = null;
        for (int i = 2; i < args.Count; i++)
        {
            if (args[i] is not ("--name" or "--id" or "--icon")) return Fail("hook takes only --name, --id and --icon: unexpected " + args[i]);
            if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1])) return Fail(args[i] + " needs a value");
            string value = args[++i].Trim();
            switch (args[i - 1])
            {
                case "--name": name = value; break;
                case "--id": id = value; break;
                default: icon = value; break;
            }
        }
        // Without a name the sessions are the format's own tool, told apart by the format; a named tool by its name.
        id ??= name is null ? format : ToolId(name);
        return new(NotifyCommandKind.Hook, Hook: new AgentHookCommand(format, name ?? AgentHookFormats.DefaultName(format), id, icon));
    }

    // brim agent report --tool NAME --session ID --state STATE [--project P] [--title T] [--message M] [--icon PATH]: a session's
    // state for a tool without hooks BrimDeck knows, from the user's own script. The icon is the session's from this report on
    // (AgentIconCopies); a report without one keeps the session's, and "none" takes it away.
    private static NotifyCommand AgentReport(IReadOnlyList<string> args)
    {
        var message = new NoticeMessage { Type = NoticeTypes.Agent };
        for (int i = 2; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help") return new(NotifyCommandKind.Help);
            if (arg is not ("--tool" or "--session" or "--state" or "--project" or "--title" or "--message" or "--icon"))
                return Fail("agent report takes --tool, --session, --state, --project, --title, --message and --icon: unexpected " + arg);
            if (i + 1 >= args.Count) return Fail(arg + " needs a value");
            string value = args[++i];
            switch (arg)
            {
                case "--tool": message.AppName = value.Trim(); message.AppId = ToolId(value); break;
                case "--session": message.Session = value.Trim(); break;
                case "--state": message.State = value.Trim().ToLowerInvariant(); break;
                case "--project": message.Context = value; break;
                case "--title": message.Title = value; break;
                case "--icon":
                    if (string.IsNullOrWhiteSpace(value)) return Fail("--icon needs a value");
                    if (value.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) { message.HideIcon = true; message.Icon = null; }
                    else { message.Icon = value.Trim(); message.HideIcon = null; }
                    break;
                default: message.Body = value; break;
            }
        }
        if (string.IsNullOrWhiteSpace(message.AppName) || string.IsNullOrWhiteSpace(message.Session) || string.IsNullOrWhiteSpace(message.State))
            return Fail("agent report needs --tool, --session and --state");
        if (!AgentSessionStates.All.Contains(message.State)) return Fail("unknown state: " + message.State + " (" + string.Join(", ", AgentSessionStates.All) + ")");
        return new(NotifyCommandKind.Send, message);
    }

    // A tool's id from its name: lower case letters and digits, other characters as "-".
    public static string ToolId(string name)
    {
        var id = new string([.. name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]).Trim('-');
        return id.Length > 0 ? (id.Length > 48 ? id[..48] : id) : "tool";
    }

    // brim notify list [--json] [-s SOURCE]: only the notices of that source when -s names one; BRIM_SOURCE does not filter.
    private static NotifyCommand List(IReadOnlyList<string> args)
    {
        var message = new NoticeMessage { Type = NoticeTypes.List };
        bool json = false;
        for (int i = 2; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg == "--json") json = true;
            else if (arg is "-h" or "--help") return new(NotifyCommandKind.Help);
            else if (arg is "-s" or "--source")
            {
                if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1])) return Fail(arg + " needs a value");
                message.AppName = args[++i];
            }
            else if (arg.StartsWith("--source=", StringComparison.Ordinal) && arg.Length > "--source=".Length) message.AppName = arg["--source=".Length..];
            else return Fail("list takes only --json and --source: unexpected " + arg);
        }
        return new(NotifyCommandKind.List, message, JsonOutput: json);
    }

    private static NotifyCommand Verbs(string group, string? given, string first, string second)
        => Fail(given is null or "-h" or "--help" ? $"{group} takes {first} or {second}: brim {group} {first} ..." : $"unknown command: {group} {given} ({group} takes {first} or {second})");

    private static NotifyCommand Fail(string error) => new(NotifyCommandKind.Error, Error: error);
}
