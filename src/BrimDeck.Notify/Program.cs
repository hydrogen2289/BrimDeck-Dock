using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using BrimDeck.Native;
using BrimDeck.Protocol;

namespace BrimDeck.Notify;

// BrimDeck's command line for Windows, built twice from this file: brim.exe (BrimDeck.Cli, "brim <object> <action>") and
// BrimDeck.Notify.exe (brim-notify's earlier way of writing the same commands, and the relay WSL uses). Which one this is
// follows from the assembly's name. Exit codes: 0 delivered (or filtered by the user's rules), 1 usage error, 2 refused by
// BrimDeck, 3 BrimDeck is not running or its notices are off, 4 and 5 a notice that was waited for was dismissed or ran out of
// time; "run" exits with the program's own code.
internal static class Program
{
    private static readonly bool Brim = typeof(Program).Assembly.GetName().Name == "brim";
    private static string Name => Brim ? "brim" : "brim-notify";
    // After the reply, how long past the notice's own time the result is waited for before the link counts as lost.
    private static readonly TimeSpan ResultSlack = TimeSpan.FromSeconds(20);

    // How long BrimDeck may take to answer one message; a BrimDeck that hangs must not hang a script with it (life-L10).
    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(10);

    private static async Task<int> Main(string[] args)
    {
        // UTF-8 for what brim-notify prints, then the console's own code page back: the console is shared with the shell and
        // what runs after. Without a console the setting may fail, which must not keep the notice from being sent.
        Encoding? previous = null;
        try { previous = Console.OutputEncoding; Console.OutputEncoding = new UTF8Encoding(false); }
        catch (IOException) { previous = null; }
        try
        {
            var command = Brim ? BrimCommandLine.Parse(args, Environment.GetEnvironmentVariable(BrimCommandLine.SourceVariable)) : NotifyCommandLine.Parse(args);
            if (command.Kind == NotifyCommandKind.Stdio) return await RelayAsync(Console.OpenStandardInput(), Console.OpenStandardOutput());
            return await NotifyCli.RunAsync(command, new NotifySender(Version, SendAsync, Start,
                Unreachable: "BrimDeck is not running, or notices are switched off in its settings.",
                NotReceiving: "BrimDeck is not receiving notices (not running, or notices are off).")
            {
                Name = Name, Usage = Brim ? BrimCommandLine.Usage : NotifyCommandLine.Usage, SendWaiting = SendWaitingAsync, SendQuick = SendQuickAsync
            });
        }
        finally
        {
            if (previous is not null)
                try { Console.OutputEncoding = previous; }
                catch (IOException) { }
        }
    }

    private static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    internal static string PipeName()
        => NoticeProtocol.PipeName(Process.GetCurrentProcess().SessionId, WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);

    // wait: how long to wait for the pipe; it is not there while BrimDeck is closed.
    private static async Task<NamedPipeClientStream?> ConnectAsync(int wait = 2000)
    {
        // A pipe another account created under the same name is refused before anything is sent (PipeOwner).
        var pipe = new NamedPipeClientStream(".", PipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(wait);
            if (PipeOwner.IsMine(pipe)) return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { }
        await pipe.DisposeAsync();
        return null;
    }

    private static async Task<NoticeMessage?> SendAsync(NoticeMessage message)
    {
        message.EventId ??= Guid.NewGuid().ToString("N");
        NoticeProtocol.Stamp(message, DateTimeOffset.UtcNow);
        await using var pipe = await ConnectAsync();
        if (pipe is null) return null;
        return (await NoticeFrames.ExchangeAsync(pipe, message, ReplyWait)).Reply;
    }

    // A hook's report: the pipe is waited for only briefly, and the reply for a few seconds, so that a closed or busy BrimDeck
    // holds up the coding agent's every prompt and tool by little.
    private static async Task<NoticeMessage?> SendQuickAsync(NoticeMessage message)
    {
        message.EventId ??= Guid.NewGuid().ToString("N");
        NoticeProtocol.Stamp(message, DateTimeOffset.UtcNow);
        await using var pipe = await ConnectAsync(400);
        if (pipe is null) return null;
        return (await NoticeFrames.ExchangeAsync(pipe, message, TimeSpan.FromSeconds(3))).Reply;
    }

    // A notice that waits: the reply, then on the same connection how the notice ended. Ending this process (Ctrl+C) closes
    // the connection, which closes the notice in BrimDeck.
    private static async Task<(NoticeMessage? Reply, NoticeMessage? Result)> SendWaitingAsync(NoticeMessage message)
    {
        message.EventId ??= Guid.NewGuid().ToString("N");
        NoticeProtocol.Stamp(message, DateTimeOffset.UtcNow);
        await using var pipe = await ConnectAsync();
        if (pipe is null) return (null, null);
        var reply = (await NoticeFrames.ExchangeAsync(pipe, message, ReplyWait)).Reply;
        if (reply?.Waiting != true) return (reply, null);
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(message.TimeoutMs ?? NoticeProtocol.MaxTimeoutMs) + ResultSlack);
        try
        {
            while (await NoticeFrames.ReadMessageAsync(pipe, limit.Token) is { } next)
                if (next.Type == NoticeTypes.Result) return (reply, next);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        return (reply, null);
    }

    // "run"'s program, found and started as WindowsPrograms describes (sec-L1). A program that is not found exits with cmd's
    // 9009 and is still reported to BrimDeck as a finished run, as it was when cmd looked for it (C-M1).
    private static (Process? Process, int Failure, bool Report) Start(IReadOnlyList<string> program)
    {
        string name = program[0];
        string? path = Environment.GetEnvironmentVariable("PATH"), pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        var file = WindowsPrograms.Find(name, path, pathExt, File.Exists, skip: AppContext.BaseDirectory);
        if (file is null && WindowsPrograms.Reparses(name))
        {
            Console.Error.WriteLine(Name + ": " + name + " reads its arguments a second time, expanding %NAME% in them; refused. Run the program itself, or through cmd /c.");
            return (null, NotifyCli.Usage, false);
        }
        bool builtin = file is null && WindowsPrograms.IsBuiltin(name);
        if (file is null && !builtin)
        {
            // The current folder is not searched; say so when that is where the program is.
            bool here = WindowsPrograms.Find(Path.Combine(".", name), path, pathExt, File.Exists) is not null;
            Console.Error.WriteLine(Name + ": " + name + ": command not found" + (here ? " (a program in the current folder is run as ." + Path.DirectorySeparatorChar + name + ")" : ""));
            return (null, WindowsPrograms.NotFound, true);
        }
        ProcessStartInfo start;
        if (file is not null && WindowsPrograms.RunsDirectly(file))
        {
            start = new ProcessStartInfo(file) { UseShellExecute = false };
            foreach (var argument in program.Skip(1)) start.ArgumentList.Add(argument);
        }
        else
        {
            // Batch files, scripts and cmd's own commands run the way a prompt would run them. cmd by its full path: a bare
            // name is looked for in the current directory first.
            if (WindowsPrograms.CmdArguments(file ?? name, program.Skip(1), builtin) is not { } arguments)
            {
                Console.Error.WriteLine(Name + ": " + name + " runs through cmd, which cannot be given a line break in an argument; refused.");
                return (null, NotifyCli.Usage, false);
            }
            start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments) { UseShellExecute = false };
        }
        try
        {
            var process = Process.Start(start);
            if (process is null) Console.Error.WriteLine(Name + ": could not start " + name);
            return (process, NotifyCli.Usage, false);
        }
        catch (Win32Exception ex) { Console.Error.WriteLine(Name + ": could not start " + name + ": " + ex.Message); return (null, NotifyCli.Usage, false); }
    }

    // --stdio: frames from standard input go to BrimDeck one by one; each reply goes to standard output. Used by brim-notify in
    // WSL when the agent is not running. A message BrimDeck does not answer gets a "rejected" reply, so the sender never hangs.
    internal static async Task<int> RelayAsync(Stream input, Stream output)
    {
        NamedPipeClientStream? pipe = null;
        // A hook's helper waits for the pipe as briefly as a hook here does (WslLink.MarkQuick).
        int wait = WslLink.HelperPipeWait(Environment.GetEnvironmentVariable(WslLink.QuickVariable));
        try
        {
            while (true)
            {
                NoticeMessage? message;
                try { message = await NoticeFrames.ReadMessageAsync(input); }
                catch (InvalidDataException) { return NotifyCli.Refused; }
                if (message is null) return 0;
                NoticeMessage? reply = null;
                bool written = false;
                // A second connection only for a message that never reached BrimDeck: one it received may still show (W3).
                for (int attempt = 0; attempt < 2 && reply is null && !written; attempt++)
                {
                    pipe ??= await ConnectAsync(wait);
                    if (pipe is null) break;
                    (reply, written) = await NoticeFrames.ExchangeAsync(pipe, message, ReplyWait);
                    if (reply is null) { await pipe.DisposeAsync(); pipe = null; }
                }
                await NoticeFrames.WriteAsync(output, reply ?? NoticeProtocol.Reply(NoticeResults.Rejected, written ? "no-reply" : "unreachable", message.EventId));
                // The sender waits for how its notice ends: BrimDeck sends the result on the same connection, and it goes on
                // as a frame after the reply. Without one in the notice's time the sender's own wait runs out.
                if (reply?.Waiting == true && pipe is not null)
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(message.TimeoutMs ?? NoticeProtocol.MaxTimeoutMs) + ResultSlack);
                    try
                    {
                        while (await NoticeFrames.ReadMessageAsync(pipe, limit.Token) is { } next)
                            if (next.Type == NoticeTypes.Result) { await NoticeFrames.WriteAsync(output, next); break; }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
                    await pipe.DisposeAsync(); pipe = null;
                }
            }
        }
        finally { if (pipe is not null) await pipe.DisposeAsync(); }
    }
}
