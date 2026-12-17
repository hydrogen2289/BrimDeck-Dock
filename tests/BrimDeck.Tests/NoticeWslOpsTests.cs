using System.Diagnostics;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;
using BrimDeck.Protocol.DBus;

// The review of the WSL link and brim-notify (review-wsl-cli, W1 to W15).
internal static class NoticeWslOpsTests
{
    public static async Task Run(Action<string, bool> check)
    {
        WslArch(check);
        OutputVariables(check);
        await NoSecondSend(check);
        await SocketFileWatch(check);
        AgentIntake(check);
        await LongMessages(check);
        StopNotFound(check);
        RelativeIcons(check);
        ExpireTimeout(check);
        Backoff(check);
        await NoticeDBusTests.Run(check);
        await NotifyRunTests.Run(check);
        IdleProcesses(check);
        IdleTiming(check);
        BusDiscovery(check);
        NotServingAndMarkup(check);
        StackTags(check);
        Transient(check);
        IconLinks(check);
        await StatusNotConfirmed(check);
    }

    // W15: WSL agent build selection by architecture/libc and packaged binary discovery.
    private static void WslArch(Action<string, bool> check)
    {
        check("W15: selects glibc/musl x64/arm64 builds and prefers glibc over musl",
            WslPlatform.Select("x86_64 ld-linux-x86-64.so.2") == ("linux-x64", "x86_64", "glibc")
            && WslPlatform.Select("aarch64 ld-linux-aarch64.so.1") == ("linux-arm64", "aarch64", "glibc")
            && WslPlatform.Select("x86_64 ld-musl-x86_64.so.1") == ("linux-musl-x64", "x86_64", "musl")
            && WslPlatform.Select("aarch64 ld-musl-aarch64.so.1") == ("linux-musl-arm64", "aarch64", "musl")
            && WslPlatform.Select("x86_64 ld-musl-x86_64.so.1 ld-linux-x86-64.so.2").Rid == "linux-x64");
        check("W15: unsupported, mismatched, missing, or empty loaders yield no build",
            WslPlatform.Select("armv7l") == (null, "armv7l", "")
            && WslPlatform.Select("riscv64 ld-linux-riscv64-lp64d.so.1").Rid is null
            && WslPlatform.Select("aarch64 ld-linux-armhf.so.3") == (null, "aarch64", "")
            && WslPlatform.Select("x86_64") == (null, "x86_64", "")
            && WslPlatform.Select("x86_64 ld-linux-aarch64.so.1 ld-musl-aarch64.so.1").Rid is null
            && WslPlatform.Select(null) == (null, "", "") && WslPlatform.Select("") == (null, "", ""));

        string app = Path.Combine("C:", "BrimDeck");
        string Of(string rid) => Path.Combine(app, "wsl", rid, "brimdeck-agent");
        string legacy = Path.Combine(app, "wsl", "brimdeck-agent");
        var all = WslPlatform.Rids.Select(Of).ToHashSet();
        var x64Only = new HashSet<string> { Of("linux-x64") };
        var old = new HashSet<string> { legacy };
        var both = new HashSet<string> { legacy, Of("linux-x64") };
        check("W15: finds packaged RID builds and restricts legacy wsl\\brimdeck-agent fallback to linux-x64",
            WslPlatform.Rids.All(rid => WslPlatform.Find(app, rid, all.Contains) == Of(rid))
            && WslPlatform.Find(app, "linux-musl-arm64", x64Only.Contains) is null
            && WslPlatform.Find(app, "linux-x64", old.Contains) == legacy
            && WslPlatform.Find(app, "linux-arm64", old.Contains) is null && WslPlatform.Find(app, "linux-musl-x64", old.Contains) is null
            && WslPlatform.Find(app, "linux-x64", both.Contains) == Of("linux-x64")
            && WslPlatform.AnyPackaged(app, old.Contains) && WslPlatform.AnyPackaged(app, x64Only.Contains) && !WslPlatform.AnyPackaged(app, _ => false));
    }

    // W1: WSL_UTF8 is never passed on to wsl.exe, whose "--list" would then not be UTF-16.
    private static void OutputVariables(Action<string, bool> check)
    {
        var environment = new Dictionary<string, string?> { ["WSL_UTF8"] = "1", ["wsl_utf8"] = "1", ["PATH"] = @"C:\Windows", ["WSLENV"] = "X" };
        WslLink.ClearOutputVariables(environment);
        var start = new ProcessStartInfo("wsl.exe");
        start.Environment["WSL_UTF8"] = "1";
        WslLink.ClearOutputVariables(start.Environment);
        check("W1: WSL_UTF8 is stripped case-insensitively while preserving other variables",
            !environment.Keys.Any(key => key.Equals("WSL_UTF8", StringComparison.OrdinalIgnoreCase))
            && environment.ContainsKey("PATH") && environment.ContainsKey("WSLENV")
            && !start.Environment.ContainsKey("WSL_UTF8") && start.Environment.Count > 0);
    }

    // W3 & N50-1: no duplicate send after write; reader survives a single bad frame.
    private static async Task NoSecondSend(Action<string, bool> check)
    {
        var message = new NoticeMessage { Title = "Build", EventId = "e1" };
        var refused = await NoticeFrames.ExchangeAsync(new Duplex([], failWrite: true), message, TimeSpan.FromSeconds(2));
        var watch = Stopwatch.StartNew();
        var silent = await NoticeFrames.ExchangeAsync(new Duplex([], blockRead: true), message, TimeSpan.FromMilliseconds(200));
        using var reply = new MemoryStream();
        await NoticeFrames.WriteAsync(reply, NoticeProtocol.Reply(NoticeResults.Accepted, null, "e1"));
        var answered = await NoticeFrames.ExchangeAsync(new Duplex(reply.ToArray()), message, TimeSpan.FromSeconds(2));
        check("W3: exchange distinguishes write failure, timeout-after-write, and reply; no-reply reports unreachable",
            refused is (null, false) && silent is (null, true) && watch.Elapsed < TimeSpan.FromSeconds(5)
            && answered is ({ Result: NoticeResults.Accepted, EventId: "e1" }, true)
            && NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Rejected, "no-reply"), "x") == NotifyCli.Unreachable);

        // N50-1: one message the reader fails on (an out-of-range time) is dropped and later messages are still read.
        using var frames = new MemoryStream();
        await NoticeFrames.WriteAsync(frames, new NoticeMessage { Title = "first", Kind = "event", At = "0001-01-01 00:00" });
        await NoticeFrames.WriteAsync(frames, new NoticeMessage { Title = "second" });
        frames.Position = 0;
        var handled = new List<string?>();
        var failures = new List<Exception>();
        await NoticeFrames.ReadEachAsync(frames, msg =>
        {
            handled.Add(msg.Title);
            if (msg.Title == "first") throw new ArgumentOutOfRangeException(nameof(msg));
        }, failures.Add).WaitAsync(TimeSpan.FromSeconds(5));
        check("N50-1: frame reader survives a handler exception and out-of-range time validates as bad-time",
            handled.SequenceEqual(["first", "second"]) && failures.Count == 1
            && NoticeProtocol.Validate(new NoticeMessage { Kind = "event", At = "0001-01-01 00:00" }) == "bad-time");
    }

    // W4: the CLI socket notices its file is gone instead of listening on, unreachable, for good.
    private static async Task SocketFileWatch(Action<string, bool> check)
    {
        static async Task<object> Never(CancellationToken token) { await Task.Delay(Timeout.Infinite, token); return new object(); }
        var gone = await WslLink.AcceptWhileThereAsync(Never, () => false, TimeSpan.FromMilliseconds(30), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        int looks = 0;
        var connection = new TaskCompletionSource<object>();
        var waiting = WslLink.AcceptWhileThereAsync(_ => connection.Task, () => { if (++looks == 3) connection.TrySetResult("client"); return true; }, TimeSpan.FromMilliseconds(20), CancellationToken.None);
        var accepted = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        bool cancelled = false;
        try { await WslLink.AcceptWhileThereAsync(Never, () => true, TimeSpan.FromMilliseconds(20), stop.Token).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { cancelled = true; }
        check("W4: socket watch stops when file disappears, returns client while present, and honors cancellation",
            gone is null && accepted is "client" && looks >= 3 && cancelled);
    }

    // W5: a distribution's flood is counted on the bridge's thread, before the UI thread.
    private static void AgentIntake(Action<string, bool> check)
    {
        var gate = new IntakeGate(2, TimeSpan.FromSeconds(10));
        NoticeMessage Cli(string id) => new() { Type = NoticeTypes.Notify, Origin = "cli", EventId = id, Title = "x" };
        bool ok1 = NoticeIntake.AdmitFromAgent(gate, Cli("a"), 0, out var none) && none is null && NoticeIntake.AdmitFromAgent(gate, Cli("b"), 1, out _);
        bool cliOver = !NoticeIntake.AdmitFromAgent(gate, Cli("c"), 2, out var refusal) && refusal is { Type: NoticeTypes.Reply, Result: NoticeResults.Rejected, Detail: "rate-limited", EventId: "c" };
        bool dbusOver = !NoticeIntake.AdmitFromAgent(gate, new NoticeMessage { Type = NoticeTypes.Notify, Origin = "dbus", Title = "x" }, 3, out var silent) && silent is null;
        bool control = NoticeIntake.AdmitFromAgent(gate, new NoticeMessage { Type = NoticeTypes.Close, NativeId = "1" }, 4, out _)
            && NoticeIntake.AdmitFromAgent(gate, new NoticeMessage { Type = NoticeTypes.Status }, 5, out _);
        bool afterWindow = NoticeIntake.AdmitFromAgent(gate, Cli("d"), 10_000, out _);
        check("W5: intake rate-limits CLI (with reply) and D-Bus (silently), skips Close/Status, and resets after window",
            ok1 && cliOver && dbusOver && control && afterWindow);
    }

    // W7: a long body is cut before it is sent; a message that still does not fit is a usage error, not "not running".
    private static async Task LongMessages(Action<string, bool> check)
    {
        var sent = new List<NoticeMessage>();
        var sender = new NotifySender("1", message => { sent.Add(message); return Task.FromResult<NoticeMessage?>(NoticeProtocol.Reply(NoticeResults.Accepted)); }, _ => (null, 1, false), "unreachable", "x");
        int code = await NotifyCli.RunAsync(NotifyCommandLine.Parse(["Build log", new string('日', 80_000)]), sender);
        bool bodyClipped = code == 0 && sent is [{ Body.Length: NoticeProtocol.MaxBody, Title: "Build log" }] && NoticeProtocol.Fits(sent[0]);
        sent.Clear();
        var huge = new NotifyCommand(NotifyCommandKind.Send, new NoticeMessage { Origin = "cli", Title = "x", Kind = NoticeTimes.Countdown, At = new string('9', 70_000) });
        int hugeCode = await NotifyCli.RunAsync(huge, sender);
        var clipped = new NoticeMessage { Title = new string('t', 1000), Body = "a\u202Eb" };
        NoticeProtocol.ClipTexts(clipped);
        check("W7: oversized body is clipped to fit, still-unfit payload fails as Usage, and ClipTexts strips BiDi overrides",
            bodyClipped && hugeCode == NotifyCli.Usage && sent.Count == 0
            && NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Rejected, NotifyCli.TooLarge), "x") == NotifyCli.Usage
            && clipped.Title!.Length == NoticeProtocol.MaxTitle && clipped.Body == "ab");
    }

    // W8: a stop that finds nothing says so and fails; other filtered notices still succeed.
    private static void StopNotFound(Action<string, bool> check)
    {
        var stop = NotifyCommandLine.Parse(["stop", "tea"]).Message;
        check("W8: unknown stop key is refused while muted filtered notice succeeds",
            NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Filtered, "no-timer"), "x", stop) == NotifyCli.Refused
            && NotifyCli.Report(NoticeProtocol.Reply(NoticeResults.Filtered, "muted"), "x") == 0);
    }

    // W9: a relative -i is made full from the current folder instead of being dropped by BrimDeck.
    private static void RelativeIcons(Action<string, bool> check)
    {
        string Linux(string path) => "/home/me/" + path.TrimStart('.', '/');
        string? InWsl(string icon, bool exists = false) => NotifyCommandLine.ResolveIcon(icon, false, Linux, _ => exists);
        string? OnWindows(string icon) => NotifyCommandLine.ResolveIcon(icon, true, path => Path.GetFullPath(path, @"C:\work"), _ => false);
        check("W9: resolves relative CLI icons on WSL/Windows while preserving absolute paths, theme names, URIs, and null",
            InWsl("./logo.png") == "/home/me/logo.png" && InWsl("art/logo.png") == "/home/me/art/logo.png"
            && InWsl("/usr/share/pixmaps/a.png") == "/usr/share/pixmaps/a.png"
            && InWsl("logo.png", exists: true) == "/home/me/logo.png" && InWsl("dialog-information") == "dialog-information"
            && OnWindows("logo.png") == @"C:\work\logo.png" && OnWindows(@"D:\icons\a.ico") == @"D:\icons\a.ico"
            && OnWindows("https://x/a.png") == "https://x/a.png" && InWsl("file:///tmp/a.png") == "file:///tmp/a.png"
            && NotifyCommandLine.ResolveIcon(null, true, Path.GetFullPath, File.Exists) is null
            && NoticeIntake.IconRef(OnWindows("logo.png"), NoticeOrigin.Cli, null) is not null
            && NoticeIntake.IconRef(InWsl("./logo.png"), NoticeOrigin.Cli, "Ubuntu") is not null);
    }

    // W12 & batch1 item 2: expire_timeout closes on both D-Bus and BrimDeck once when due; replacement/close cancel expiry.
    private static void ExpireTimeout(Action<string, bool> check)
    {
        var server = new NotificationServer("1");
        uint Id(ServiceOutput output) => (uint)output.Bus[0].Body[0];
        uint timed = Id(server.Handle(Notify(5000), T0));
        uint never = Id(server.Handle(Notify(0), T0));
        uint byServer = Id(server.Handle(Notify(-1), T0));
        bool before = server.NextExpiry == T0.AddSeconds(5) && server.Expire(T0.AddSeconds(4.9)).Bus.Count == 0;
        var closed = server.Expire(T0.AddSeconds(5));
        bool due = closed.Bus is [{ Member: "NotificationClosed", Body: [uint id, FreedesktopNotifications.Expired] }] && id == timed
            && server.Expire(T0.AddSeconds(60)).Bus.Count == 0 && server.NextExpiry is null && server.Dismissed(timed).Count == 0
            && server.Dismissed(never).Count == 1 && server.Dismissed(byServer).Count == 1;
        uint replaced = Id(server.Handle(Notify(3000), T0));
        server.Handle(Notify(0, replaced), T0.AddSeconds(1));
        bool replaceCancels = server.NextExpiry is null && server.Dismissed(replaced).Count == 1;
        uint closedEarly = Id(server.Handle(Notify(3000), T0));
        server.Handle(Close(closedEarly), T0);
        check("W12: positive timeout expires once, 0/-1 stay open, and replacement or CloseNotification cancels expiry",
            before && due && replaceCancels && server.NextExpiry is null && server.Expire(T0.AddSeconds(10)).Bus.Count == 0);

        var sessionServer = new NotificationServer("1", session: "server-x");
        var reply = sessionServer.Handle(new DBusMessage
        {
            Type = DBusMessageType.MethodCall, Serial = 4, Sender = ":1.7", Destination = FreedesktopNotifications.Name, Path = FreedesktopNotifications.Path,
            Interface = FreedesktopNotifications.Interface, Member = "Notify", Signature = FreedesktopNotifications.NotifySignature,
            Body = ["app", 0u, "", "T", "B", new List<object> { "open", "Open" }, new Dictionary<object, object>(), 3000]
        }, T0);
        uint actionId = (uint)reply.Bus[0].Body[0];
        var expired = sessionServer.Expire(T0.AddSeconds(3));
        check("Batch1-2: expiry also sends Close(reason=1) to BrimDeck and drops pending actions",
            expired.Bus is [{ Member: "NotificationClosed" }]
            && expired.ToBrimDeck is [{ Type: NoticeTypes.Close, Origin: "dbus", Session: "server-x", Reason: 1 } close] && close.NativeId == actionId.ToString()
            && sessionServer.ActionInvoked(actionId, "open").Count == 0);
    }

    // W14: the pause between starts grows and starts over only after an agent kept running a while.
    private static void Backoff(Action<string, bool> check)
    {
        var backoff = new RetryBackoff();
        var waits = Enumerable.Range(0, 7).Select(_ => backoff.Next().TotalSeconds).ToList();
        backoff.Ran(TimeSpan.FromSeconds(3));
        var afterShort = backoff.Next();
        backoff.Ran(RetryBackoff.Stable);
        check("W14: retry backoff doubles to cap and resets only after a stable run",
            waits.SequenceEqual([5d, 10, 20, 40, 80, 120, 120]) && afterShort == RetryBackoff.Longest && backoff.Next() == RetryBackoff.Initial);
    }

    private static DBusMessage Notify(int timeout, uint replaces = 0) => new()
    {
        Type = DBusMessageType.MethodCall, Serial = 4, Sender = ":1.7", Destination = FreedesktopNotifications.Name, Path = FreedesktopNotifications.Path,
        Interface = FreedesktopNotifications.Interface, Member = "Notify", Signature = FreedesktopNotifications.NotifySignature,
        Body = ["app", replaces, "", "Title", "Body", new List<object>(), new Dictionary<object, object>(), timeout]
    };

    private static DBusMessage Close(uint id) => new()
    {
        Type = DBusMessageType.MethodCall, Serial = 5, Sender = ":1.7", Destination = FreedesktopNotifications.Name, Path = FreedesktopNotifications.Path,
        Interface = FreedesktopNotifications.Interface, Member = "CloseNotification", Signature = "u", Body = [id]
    };

    // Writes go nowhere (or fail); reads come from readable, or wait until cancelled.
    private sealed class Duplex(byte[] readable, bool failWrite = false, bool blockRead = false) : Stream
    {
        private readonly MemoryStream _in = new(readable);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (blockRead) await Task.Delay(Timeout.Infinite, token);
            return _in.Read(buffer.Span);
        }
        public override void Write(byte[] buffer, int offset, int count) { if (failWrite) throw new IOException("broken pipe"); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
            => failWrite ? ValueTask.FromException(new IOException("broken pipe")) : ValueTask.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static readonly DateTimeOffset T0 = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

    // W2: the user's own processes keep the agent; plumbing, WSL's init and relays, and the agent's own children do not.
    private static void IdleProcesses(Action<string, bool> check)
    {
        const uint User = 1000;
        const int Self = 500;
        List<LinuxProcess> plumbing =
        [
            new(1, 0, 0, "systemd"), new(2, 1, 0, "init-systemd(Ub"), new(9, 2, 0, "init"), new(40, 2, 0, "SessionLeader"), new(41, 40, 0, "Relay(500)"),
            new(100, 1, User, "systemd"), new(101, 100, User, "(sd-pam)"), new(102, 100, User, "dbus-daemon"), new(103, 100, User, "dbus-broker-lau"),
            new(104, 103, User, "dbus-broker"), new(Self, 41, User, "brimdeck-agent"), new(501, Self, User, "stat"), new(502, 501, User, "sh"),
            new(600, 1, 0, "cron"), new(601, 1, 1001, "bash")
        ];
        var parsed = WslIdle.Parse(42, "Name:\tdbus-daemon\nUmask:\t0022\nState:\tS (sleeping)\nPid:\t42\nPPid:\t7\nUid:\t1000\t1001\t1000\t1000\n");
        check("W2: idle detection ignores plumbing/self/other users, detects user processes, survives parent cycles, and parses /proc status",
            !WslIdle.Busy(plumbing, Self, User)
            && WslIdle.Busy([.. plumbing, new(700, 41, User, "bash")], Self, User)
            && WslIdle.Busy([.. plumbing, new(701, 1, User, "python3")], Self, User)
            && WslIdle.Busy([.. plumbing, new(702, 700, User, "brimdeck-agent")], Self, User)
            && WslIdle.Busy([new(5, 6, User, "a"), new(6, 5, User, "b")], Self, User)
            && parsed == new LinuxProcess(42, 7, 1000, "dbus-daemon") && WslIdle.Parse(43, "Name:\tx\n") is null);
    }

    // W2: the agent ends only after the whole limit of idle checks; the bridge waits before restarting.
    private static void IdleTiming(Action<string, bool> check)
    {
        var clock = new IdleClock(TimeSpan.FromMinutes(5));
        bool due = !clock.Due(false, T0) && !clock.Due(false, T0.AddMinutes(4))
            && !clock.Due(true, T0.AddMinutes(4.5)) && !clock.Due(false, T0.AddMinutes(5)) && !clock.Due(false, T0.AddMinutes(9.9))
            && clock.Due(false, T0.AddMinutes(10))
            && !new IdleClock(TimeSpan.Zero).Due(false, T0) && !new IdleClock(TimeSpan.Zero).Due(false, T0.AddDays(1));
        check("W2: idle clock resets on activity, exit code is distinct, and restart waits for IdleRestart while running",
            due && !new[] { 0, NotifyCli.Usage, NotifyCli.Refused, NotifyCli.Unreachable, 127 }.Contains(WslLink.IdleExitCode)
            && !WslLink.StartAfterIdle(true, WslLink.IdleRestart - TimeSpan.FromSeconds(1))
            && !WslLink.StartAfterIdle(false, TimeSpan.FromHours(2))
            && WslLink.StartAfterIdle(true, WslLink.IdleRestart));
    }

    // W6: the session bus is looked for where libdbus and GIO look, in their order.
    private static void BusDiscovery(Action<string, bool> check)
    {
        const uint User = 1000;
        BusLookup Look(Dictionary<string, string> variables, Dictionary<string, uint> sockets, Dictionary<string, string>? files = null) => new(
            name => variables.GetValueOrDefault(name), sockets.ContainsKey, path => sockets.TryGetValue(path, out var owner) ? owner : uint.MaxValue,
            folder => (files ?? []).Keys.Where(path => path.StartsWith(folder, StringComparison.Ordinal)), path => (files ?? []).GetValueOrDefault(path), "abc123");

        check("W6: session bus follows env/runtime/WSLg fallback order and rejects sockets owned by another or unknown user",
            DBusConnection.SessionAddress(User, Look(new() { ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/x", ["XDG_RUNTIME_DIR"] = "/run/user/1000" }, new() { ["/run/user/1000/bus"] = User })) == "unix:path=/x"
            && DBusConnection.SessionAddress(User, Look(new() { ["XDG_RUNTIME_DIR"] = "/run/user/1000/" }, new() { ["/run/user/1000/bus"] = User })) == "unix:path=/run/user/1000/bus"
            && DBusConnection.SessionAddress(User, Look(new() { ["XDG_RUNTIME_DIR"] = "/mnt/wslg/runtime-dir" }, new() { ["/run/user/1000/bus"] = User })) == "unix:path=/run/user/1000/bus"
            && DBusConnection.SessionAddress(User, Look(new() { ["XDG_RUNTIME_DIR"] = "/tmp/evil" }, new() { ["/tmp/evil/bus"] = 1001 })) is null
            && DBusConnection.SessionAddress(uint.MaxValue, Look(new() { ["XDG_RUNTIME_DIR"] = "/run/user/x" }, new() { ["/run/user/x/bus"] = uint.MaxValue })) is null);

        var autolaunch = new Dictionary<string, string>
        {
            ["/home/u/.dbus/session-bus/other-0"] = "DBUS_SESSION_BUS_ADDRESS=unix:abstract=/tmp/other\n",
            ["/home/u/.dbus/session-bus/abc123-0"] = "# This file allows processes on the machine\nDBUS_SESSION_BUS_ADDRESS='unix:abstract=/tmp/dbus-Q,guid=1'\nDBUS_SESSION_BUS_PID=88\n",
            ["/home/u/.dbus/session-bus/abc123-1"] = "DBUS_SESSION_BUS_ADDRESS=unix:abstract=/tmp/display1\n"
        };
        check("W6: autolaunch matches machine-id and DISPLAY and parses display numbers",
            DBusConnection.SessionAddress(User, Look(new() { ["HOME"] = "/home/u", ["DISPLAY"] = ":0.0" }, [], autolaunch)) == "unix:abstract=/tmp/dbus-Q,guid=1"
            && DBusConnection.SessionAddress(User, Look(new() { ["HOME"] = "/home/u", ["DISPLAY"] = ":2" }, [], autolaunch)) is null
            && DBusConnection.SessionAddress(User, Look(new() { ["HOME"] = "/home/u" }, [], autolaunch)) is null
            && DBusConnection.DisplayNumber(":0") == "0" && DBusConnection.DisplayNumber("host:10.0") == "10" && DBusConnection.DisplayNumber("x") is null && DBusConnection.DisplayNumber(":") is null);
    }

    // W10 & W11: NotServing error reply and body-markup handling.
    private static void NotServingAndMarkup(Action<string, bool> check)
    {
        var call = ActionNotify([]);
        var output = NotificationServer.NotServing(call);
        call.Flags |= DBusMessage.NoReplyExpected;
        var notice = FreedesktopNotifications.ToNotice(Body("Vec<u8> & co", "if a&lt;b and c&gt;d <b>bold</b>"), 1);
        check("W10/W11: NotServing replies with UnknownMethod (unless NoReplyExpected); body-markup decodes body only",
            output.Bus is [{ Type: DBusMessageType.Error, ErrorName: NotificationServer.UnknownMethod } error] && error.ReplySerial == call.Serial && output.ToBrimDeck.Count == 0
            && NotificationServer.NotServing(call).Bus.Count == 0
            && FreedesktopNotifications.Capabilities.Contains("body-markup")
            && notice.Title == "Vec<u8> & co" && notice.Body == "if a<b and c>d bold");
    }

    // I1: an OSD's tag replaces the notice it sent before, within the same application only.
    private static void StackTags(Action<string, bool> check)
    {
        bool hints = FreedesktopNotifications.StackHints.All(hint =>
            FreedesktopNotifications.ToNotice(Body("Volume", "", new() { [hint] = new DBusVariant("s", "volume") }), 1).ReplaceId == "stack:volume")
            && FreedesktopNotifications.ToNotice(Body("x", ""), 1).ReplaceId is null;
        var hub = new NoticeHub();
        NoticeInput Input(uint id, string app, int level)
        {
            var message = FreedesktopNotifications.ToNotice(["", 0u, "", "Volume " + level, "", new List<object>(), new Dictionary<object, object> { ["synchronous"] = new DBusVariant("s", "volume") }, -1], id);
            message.AppName = app; message.Session = "server-1";
            return NoticeIntake.FromAgent(message, "Ubuntu", agentIsServer: true, T0);
        }
        var first = hub.Receive(Input(1, "osd", 10), T0);
        var second = hub.Receive(Input(2, "osd", 20), T0.AddSeconds(1));
        var other = hub.Receive(Input(3, "other", 30), T0.AddSeconds(2));
        check("I1: stack hints replace within the same application only",
            hints && first.Receipt == NoticeReceipt.Accepted && second.Receipt == NoticeReceipt.Updated
            && other.Receipt == NoticeReceipt.Accepted && hub.Notices.Count == 2 && hub.Notices.Any(n => n.Title == "Volume 20"));
    }

    // I1: a transient notice shows and is listed, but is never written to the saved notices.
    private static void Transient(Action<string, bool> check)
    {
        bool parsed = FreedesktopNotifications.ToNotice(Body("x", "", new() { ["transient"] = new DBusVariant("b", true) }), 1).Transient == true
            && FreedesktopNotifications.ToNotice(Body("x", "", new() { ["transient"] = new DBusVariant("y", (byte)1) }), 1).Transient == true
            && FreedesktopNotifications.ToNotice(Body("x", "", new() { ["transient"] = new DBusVariant("b", false) }), 1).Transient is null;

        var message = FreedesktopNotifications.ToNotice(Body("Copied", "", new() { ["transient"] = new DBusVariant("b", true) }), 7);
        message.Session = "s";
        var hub = new NoticeHub();
        var outcome = hub.Receive(NoticeIntake.FromAgent(message, "Ubuntu", agentIsServer: true, T0), T0);
        hub.Receive(NoticeIntake.FromAgent(new NoticeMessage { Origin = "dbus", Session = "s", NativeId = "8", Title = "Kept", AppName = "app" }, "Ubuntu", true, T0), T0);

        var folder = Path.Combine(Path.GetTempPath(), "brimdeck-wsl2-" + Guid.NewGuid().ToString("N"));
        try
        {
            var history = new NoticeHistory(folder, new NoticeHistory.PlainProtector());
            history.Save(hub.Notices, []);
            check("I1: transient notices are parsed and displayed in hub, but excluded from persisted history",
                parsed && outcome.Receipt == NoticeReceipt.Accepted && outcome.Notice is { Transient: true } && hub.Notices.Count == 2
                && history.Load(out var saved, out _) == NoticeHistoryState.Loaded && saved is [{ Title: "Kept", Transient: false }]);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    // I1: icons that are links within the icon folders are sent as the files they lead to; traversal/escapes/loops are blocked.
    private static void IconLinks(Action<string, bool> check)
    {
        var links = new Dictionary<string, string>
        {
            ["/usr/share/icons/hicolor/48x48/apps/apport.png"] = "../mimetypes/apport-real.png",
            ["/usr/share/icons/hicolor/48x48/mimetypes/apport-real.png"] = "/usr/share/pixmaps/apport.png",
            ["/usr/share/icons/hicolor/48x48/apps/escape.png"] = "../../../../../../home/u/secret.png",
            ["/usr/share/icons/hicolor/48x48/apps/away.png"] = "/home/u/x.png",
            ["/usr/share/icons/hicolor/48x48/apps/loop.png"] = "loop.png",
            ["/home/u/link.png"] = "/usr/share/pixmaps/apport.png",
            ["/usr/share/icons/hicolor/48x48/apps/broken.png"] = "gone.png"
        };
        var files = new HashSet<string> { "/usr/share/pixmaps/apport.png", "/home/u/secret.png", "/home/u/x.png", "/usr/share/icons/hicolor/64x64/apps/away.png", "/usr/share/icons/hicolor/48x48/apps/plain.png" };
        string? Resolve(string? icon) => LinuxIcons.Resolve(icon, links.GetValueOrDefault, files.Contains);

        check("I1: icon symlinks resolve only within allowed icon trees and refuse escapes, loops, dangling links, and traversal",
            Resolve("apport") == "/usr/share/pixmaps/apport.png"
            && Resolve("/usr/share/icons/hicolor/48x48/apps/apport.png") == "/usr/share/pixmaps/apport.png"
            && Resolve("plain") == "plain"
            && Resolve("away") == "away" && Resolve("escape") == "escape"
            && Resolve("/home/u/link.png") == "/home/u/link.png"
            && Resolve("loop") == "loop" && Resolve("broken") == "broken"
            && Resolve("../apport") == "../apport" && Resolve("a/b") == "a/b" && Resolve("file:///x.png") == "file:///x.png" && Resolve(null) is null
            && LinuxIcons.Normalize("/a/../../b") is null && LinuxIcons.Normalize("/usr//share/./icons/x/../y.png") == "/usr/share/icons/y.png");
    }

    // review-batch1 item 6: a status written but not answered is not reported as receiving.
    private static async Task StatusNotConfirmed(Action<string, bool> check)
    {
        NotifySender Sender(NoticeMessage? reply) => new("1", _ => Task.FromResult(reply), _ => (null, 127, false), "unreachable", "not receiving");
        var status = NotifyCommandLine.Parse(["status"]);
        var output = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            check("Batch1-6: status requires an Accepted reply and treats no-reply or null as unreachable",
                await NotifyCli.RunAsync(status, Sender(NoticeProtocol.Reply(NoticeResults.Rejected, "no-reply"))) == NotifyCli.Unreachable
                && await NotifyCli.RunAsync(status, Sender(null)) == NotifyCli.Unreachable
                && await NotifyCli.RunAsync(status, Sender(NoticeProtocol.Reply(NoticeResults.Accepted, "agent server"))) == 0);
        }
        finally { Console.SetOut(output); }
    }

    private static object[] Body(string summary, string body, Dictionary<object, object>? hints = null)
        => ["app", 0u, "", summary, body, new List<object>(), hints ?? new Dictionary<object, object>(), -1];

    private static DBusMessage ActionNotify(object[] actions) => new()
    {
        Type = DBusMessageType.MethodCall, Serial = 9, Sender = ":1.7", Destination = ":1.3", Path = FreedesktopNotifications.Path,
        Interface = FreedesktopNotifications.Interface, Member = "Notify", Signature = FreedesktopNotifications.NotifySignature,
        Body = ["app", 0u, "", "T", "B", actions.ToList(), new Dictionary<object, object>(), -1]
    };
}
