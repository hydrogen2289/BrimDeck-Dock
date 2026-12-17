using System.Diagnostics;
using System.Text;
using BrimDeck.Protocol;

// brim-notify command lookup, arguments, refusal and process exit status.
internal static class NotifyRunTests
{
    internal static async Task Run(Action<string, bool> check)
    {
        ProgramSearch(check);
        RejectedArguments(check);
        CmdThroughCmd(check);
        ExitCodes(check);
        await NotFoundIsReported(check);
    }

    private static void ProgramSearch(Action<string, bool> check)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\BrimDeck\git.exe", @"C:\tools\git.exe", @"C:\scripts\build.bat", @"C:\scripts\tool.py", @"C:\work\make.exe", @"C:\work\run.cmd"
        };
        const string path = @"C:\tools;relative\dir;""C:\scripts"";;", pathExt = ".COM;.EXE;.BAT;.CMD";
        string? Find(string name, string p = path, string? skip = null) => WindowsPrograms.Find(name, p, pathExt, files.Contains, skip)?.ToLowerInvariant();
        check("Program search resolves PATH/PATHEXT/explicit paths, skips BrimDeck folder & relative entries, and rejects wildcards/bare files",
            Find("git") == @"c:\tools\git.exe" && Find("build") == @"c:\scripts\build.bat" && Find("build.bat") == @"c:\scripts\build.bat"
            && Find("tool.py", @"C:\scripts") == @"c:\scripts\tool.py" && Find(@"C:\work\make") == @"c:\work\make.exe" && Find(@"C:\work\run.cmd") == @"c:\work\run.cmd"
            && Find("make") is null && Find("") is null && Find("g*t") is null
            && WindowsPrograms.Find("x", @"relative", pathExt, name => name.EndsWith(@"relative\x.exe", StringComparison.OrdinalIgnoreCase)) is null
            && WindowsPrograms.Find("tool", @"C:\scripts", pathExt, name => name == @"C:\scripts\tool") is null
            && Find("git", @"C:\BrimDeck;C:\tools", @"C:\BrimDeck\") == @"c:\tools\git.exe"
            && Find("git", @"""C:\BrimDeck\"";C:\tools", @"C:\brimdeck") == @"c:\tools\git.exe"
            && Find("git", @"C:\BrimDeck;C:\tools") == @"c:\brimdeck\git.exe");

        check("Direct-run executables vs cmd scripts and reparsing builtins (call/start refused)",
            WindowsPrograms.RunsDirectly(@"C:\tools\git.exe") && WindowsPrograms.RunsDirectly(@"C:\x\a.COM")
            && !WindowsPrograms.RunsDirectly(@"C:\scripts\build.bat") && !WindowsPrograms.RunsDirectly(@"C:\scripts\tool.py")
            && WindowsPrograms.Reparses("call") && WindowsPrograms.Reparses("START") && !WindowsPrograms.Reparses("echo") && !WindowsPrograms.Reparses("callme")
            && !WindowsPrograms.IsBuiltin("call") && !WindowsPrograms.IsBuiltin("start") && WindowsPrograms.IsBuiltin("echo") && WindowsPrograms.IsBuiltin("DIR") && !WindowsPrograms.IsBuiltin("git"));
    }

    private static void RejectedArguments(Action<string, bool> check)
    {
        check("CmdArguments refuses line breaks, NUL bytes, quotes, and trailing backslashes in program path",
            new[] { "a\nb", "a\rb", "a\0b" }.All(value => WindowsPrograms.CmdArguments(@"C:\b.bat", [value], false) is null)
            && WindowsPrograms.CmdArguments("C:\\a\"b.bat", [], false) is null
            && WindowsPrograms.CmdArguments(@"C:\a\", [], false) is null);
    }

    private static void CmdThroughCmd(Action<string, bool> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(Path.GetTempPath(), "BrimDeck-wsl2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var batch = Path.Combine(folder, "args.bat");
            File.WriteAllText(batch, string.Join("\r\n",
                "@echo off", "chcp 65001 >nul", "echo 1=[%1]", "echo 2=[%2]", "set \"v=%~1\"", "setlocal enabledelayedexpansion", "echo t=[!v!]", "endlocal", ""), new UTF8Encoding(false));
            var release = Path.Combine(folder, "release.bat");
            File.WriteAllText(release, string.Join("\r\n", "@echo off", "if \"%1\"==\"release\" echo matched", "set NAME=%1", "echo name=%NAME%", "exit /b 7", ""));

            bool normal = Run(release, false, "release").SequenceEqual(["matched", "name=release"])
                && Run(release, false, out int code, "x") is not null && code == 7
                && Run(batch, false, "release") is var plain && plain.Contains("1=[release]") && plain.Contains("2=[]")
                && Run(batch, false, "a b", "c") is var spaced && spaced.Contains("1=[\"a b\"]") && spaced.Contains("t=[a b]") && spaced.Contains("2=[c]")
                && Run(batch, false, "Release %s").Contains("t=[Release %s]")
                && Run(batch, false, "中文 ✓").Contains("t=[中文 ✓]")
                && Run("echo", true, "hello").SequenceEqual(["hello"]);
            check("Batch execution preserves unquoted/spaced/Unicode arguments, exit code, and builtin echo", normal);

            var injected = Run(batch, false, "x\" & echo INJECTED & \"", "a & echo INJECTED", "(echo INJECTED)", "^& echo INJECTED");
            check("cmd.exe quoting blocks variable expansion, metacharacters, and command injection in batch and builtins",
                Run(batch, false, "%PATH%", "%~1%") is var env && env.Contains("t=[%PATH%]") && env.Contains("2=[\"%~1%\"]")
                && Run(batch, false, "!OS!").Contains("t=[!OS!]")
                && Run(batch, false, "&|^<>()").Contains("t=[&|^<>()]")
                && !injected.Any(line => line.StartsWith("INJECTED", StringComparison.Ordinal)) && injected.Contains("2=[\"a & echo INJECTED\"]")
                && Run("echo", true, "a & echo INJECTED").SequenceEqual(["\"a & echo INJECTED\""]));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static List<string> Run(string program, bool builtin, params string[] arguments) => Run(program, builtin, out _, arguments) ?? [];

    private static List<string>? Run(string program, bool builtin, out int code, params string[] arguments)
    {
        code = -1;
        var line = WindowsPrograms.CmdArguments(program, arguments, builtin);
        if (line is null) return null;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), line)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        code = process.ExitCode;
        return output.Split('\n').Select(text => text.TrimEnd('\r', ' ')).Where(text => text.Length > 0).ToList();
    }

    private static void ExitCodes(Action<string, bool> check)
    {
        var error = Console.Error;
        Console.SetError(TextWriter.Null);
        try
        {
            check("brim-notify exit codes: unreachable, refused, delivered, filtered",
                NotifyCli.Report(null, "x") == NotifyCli.Unreachable && NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Rejected, "bad-time"), "x") == NotifyCli.Refused
                && NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Accepted), "x") == 0 && NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Filtered), "x") == 0);
        }
        finally { Console.SetError(error); }
    }

    private static async Task NotFoundIsReported(Action<string, bool> check)
    {
        var sent = new List<NoticeMessage>();
        var sender = new NotifySender("1",
            message => { sent.Add(message); return Task.FromResult<NoticeMessage?>(NoticeProtocol.Reply(NoticeResults.Accepted)); },
            _ => (null, WindowsPrograms.NotFound, true), "x", "x");
        int code = await NotifyCli.RunAsync(NotifyCommandLine.Parse(["run", "--", "nope", "a"]), sender);
        bool notFound = code == 9009 && sent is [{ ExitCode: 9009 }];
        sent.Clear();
        var quiet = sender with { Start = _ => (null, NotifyCli.Usage, false) };
        check("Missing program exits 9009 and reports run; refused start reports nothing",
            notFound && await NotifyCli.RunAsync(NotifyCommandLine.Parse(["run", "--", "x"]), quiet) == NotifyCli.Usage && sent.Count == 0);
    }
}
