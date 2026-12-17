using System.Buffers.Binary;
using BrimDeck.Protocol;
using BrimDeck.Protocol.DBus;

// Wire framing, protocol validation, brim-notify CLI, D-Bus binary codec, NotificationServer, NotificationMonitor, and markup.
internal static class NoticeProtocolTests
{
    public static async Task Run(Action<string, bool> check)
    {
        await Frames(check);
        Validation(check);
        CommandLine(check);
        DBusWire(check);
        Server(check);
        MonitorAndMarkup(check);
    }

    private static async Task Frames(Action<string, bool> check)
    {
        var stream = new MemoryStream();
        await NoticeFrames.WriteAsync(stream, new NoticeMessage { Title = "构建完成", Body = "测试已通过 ✓", Progress = .5 });
        await NoticeFrames.WriteAsync(stream, new NoticeMessage { Type = NoticeTypes.Status });
        stream.Position = 0;
        var first = await NoticeFrames.ReadMessageAsync(stream);
        var second = await NoticeFrames.ReadMessageAsync(stream);
        var end = await NoticeFrames.ReadMessageAsync(stream);
        var json = System.Text.Encoding.UTF8.GetString(NoticeProtocol.Serialize(new NoticeMessage { Title = "x" }));
        string a = NoticeProtocol.PipeName(1, "S-1-5-21-1"), b = NoticeProtocol.PipeName(1, "S-1-5-21-1"), c = NoticeProtocol.PipeName(2, "S-1-5-21-1"), d = NoticeProtocol.PipeName(1, "S-1-5-21-2");
        check("Frames: round-trips UTF-8 frames, omits nulls, and derives stable per-user/session pipe names",
            first is { Title: "构建完成", Body: "测试已通过 ✓", Progress: .5 } && second?.Type == NoticeTypes.Status && end is null
            && !json.Contains("body", StringComparison.Ordinal) && a == b && a != c && a != d && !a.Contains('\\') && a.Length < 64);

        var oversize = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(oversize, NoticeProtocol.MaxFrame + 1);
        var negative = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(negative, -1);
        var cut = new byte[6]; BinaryPrimitives.WriteInt32LittleEndian(cut, 10);
        var garbage = new MemoryStream(); garbage.Write([3, 0, 0, 0]); garbage.Write("abc"u8); garbage.Position = 0;
        check("Frames: refuses oversize, negative, truncated, non-JSON frames and oversize writes",
            await Throws<InvalidDataException>(() => NoticeFrames.ReadAsync(new MemoryStream(oversize)))
            && await Throws<InvalidDataException>(() => NoticeFrames.ReadAsync(new MemoryStream(negative)))
            && await Throws<InvalidDataException>(() => NoticeFrames.ReadAsync(new MemoryStream(cut)))
            && await Throws<InvalidDataException>(() => NoticeFrames.ReadAsync(new MemoryStream([1, 0])))
            && await Throws<InvalidDataException>(() => NoticeFrames.ReadMessageAsync(garbage))
            && await Throws<InvalidDataException>(() => NoticeFrames.WriteAsync(new MemoryStream(), new NoticeMessage { Actions = Enumerable.Range(0, 3000).Select(i => new NoticeActionInfo { Key = "k" + i, Label = new string('x', 30) }).ToList() })));
    }

    private static void Validation(Action<string, bool> check)
    {
        var long_ = new NoticeMessage { Title = new string('标', 1000), Body = "a\u0007b\r\nc\td", Actions = Enumerable.Range(0, 20).Select(i => new NoticeActionInfo { Key = "k" + i, Label = "L" }).Append(new NoticeActionInfo { Key = "", Label = "x" }).ToList() };
        check("Validation: rejects empty/bad version/type/progress/duration, clips limits, and preserves surrogate pairs",
            NoticeProtocol.Validate(new NoticeMessage { Title = " ", Body = "" }) == "empty"
            && NoticeProtocol.Validate(new NoticeMessage { ExitCode = 1 }) is null
            && NoticeProtocol.Validate(new NoticeMessage { Version = 99, Title = "x" }) == "unsupported-version"
            && NoticeProtocol.Validate(new NoticeMessage { Type = "exec", Title = "x" }) == "unknown-type"
            && NoticeProtocol.Validate(new NoticeMessage { Title = "x", Progress = 1.5 }) == "bad-progress"
            && NoticeProtocol.Validate(new NoticeMessage { Title = "x", Progress = double.NaN }) == "bad-progress"
            && NoticeProtocol.Validate(new NoticeMessage { ExitCode = 0, DurationMs = long.MaxValue }) == "bad-duration"
            && NoticeProtocol.Validate(new NoticeMessage { ExitCode = 0, DurationMs = -1 }) == "bad-duration"
            && NoticeProtocol.Validate(new NoticeMessage { ExitCode = 0, DurationMs = NoticeProtocol.MaxDurationMs }) is null
            && NoticeProtocol.Validate(long_) is null && long_.Title!.Length == NoticeProtocol.MaxTitle && long_.Body == "a b\nc\td" && long_.Actions!.Count == NoticeProtocol.MaxActions
            && NoticeProtocol.Clip("ab😀", 3) == "ab");
    }

    private static void CommandLine(Action<string, bool> check)
    {
        var send = NotifyCommandLine.Parse(["构建完成", "测试已通过", "-s", "make", "--priority", "HIGH", "--progress=40", "-r", "build-1"]);
        var run = NotifyCommandLine.Parse(["run", "--title", "测试", "--", "dotnet", "test", "--no-build"]);
        var bare = NotifyCommandLine.Parse(["run", "make", "-j8"]);
        check("brim-notify CLI: parses send, negative body, dash values, run/status/stdio/help, and rejects bad options",
            send is { Kind: NotifyCommandKind.Send, Message: { Title: "构建完成", Body: "测试已通过", AppName: "make", Priority: "high", Progress: .4, ReplaceId: "build-1", Origin: "cli" } }
            && NotifyCommandLine.Parse(["Temp", "-5"]).Message?.Body == "-5"
            && NotifyCommandLine.Parse(["-t", "-x-", "-b", "--y"]).Message is { Title: "-x-", Body: "--y" }
            && NotifyCommandLine.Parse(["x", "--source=-odd"]).Message?.AppName == "-odd"
            && run is { Kind: NotifyCommandKind.Run, Program: ["dotnet", "test", "--no-build"] }
            && NotifyCommandLine.RunResult(run.Message!, 2, TimeSpan.FromSeconds(3)) is { ExitCode: 2, DurationMs: 3000, Category: "error", Command: "dotnet" }
            && bare is { Kind: NotifyCommandKind.Run, Program: ["make", "-j8"] }
            && NotifyCommandLine.Parse(["status"]).Kind == NotifyCommandKind.Status && NotifyCommandLine.Parse(["--stdio"]).Kind == NotifyCommandKind.Stdio
            && NotifyCommandLine.Parse([]).Kind == NotifyCommandKind.Help
            && NotifyCommandLine.Parse(["x", "--nope", "1"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["x", "-s", "-r", "build-1"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["a", "b", "c"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["a", "--progress", "101"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["a", "-c", "spam"]).Kind == NotifyCommandKind.Error
            && NotifyCommandLine.Parse(["run", "--"]).Kind == NotifyCommandKind.Error);
    }

    private static object[] NotifyBody(uint replaces = 0, string summary = "Build", string body = "<b>All</b> tests &amp; checks passed", IList<object>? actions = null, Dictionary<object, object>? hints = null)
        => ["make", replaces, "dialog-information", summary, body, actions ?? new List<object> { "default", "Open", "retry", "Retry" },
            hints ?? new Dictionary<object, object>
            {
                ["urgency"] = new DBusVariant("y", (byte)2),
                ["category"] = new DBusVariant("s", "transfer.complete"),
                ["desktop-entry"] = new DBusVariant("s", "org.example.Make"),
                ["value"] = new DBusVariant("i", 40),
                ["image-data"] = new DBusVariant("(iiibiiay)", new object[] { 2, 1, 8, true, 8, 4, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 } })
            }, -1];

    private static void DBusWire(Action<string, bool> check)
    {
        var call = DBusMessage.Call(FreedesktopNotifications.Name, FreedesktopNotifications.Path, FreedesktopNotifications.Interface, "Notify", FreedesktopNotifications.NotifySignature, NotifyBody());
        call.Serial = 7; call.Sender = ":1.42";
        var bytes = call.Encode();
        var decoded = DBusMessage.Decode(bytes);
        var hints = (IDictionary<object, object>)decoded.Body[6];
        var image = (object[])((DBusVariant)hints["image-data"]).Value;
        check("D-Bus wire: encodes/decodes Notify with nested variants and splits signatures",
            DBusMessage.TotalLength(bytes) == bytes.Length && decoded is { Member: "Notify", Serial: 7, Sender: ":1.42" }
            && (string)decoded.Body[3] == "Build" && ((byte[])image[6]).Length == 8 && (bool)image[3]
            && DBusSignatures.Split("susssasa{sv}i").SequenceEqual(["s", "u", "s", "s", "s", "as", "a{sv}", "i"]));

        byte[] big =
        [
            (byte)'B', 2, 0, 1, 0, 0, 0, 4, 0, 0, 0, 9, 0, 0, 0, 15,
            5, 1, (byte)'u', 0, 0, 0, 0, 3, 8, 1, (byte)'g', 0, 1, (byte)'u', 0, 0,
            0, 0, 0, 42
        ];
        var reply = DBusMessage.Decode(big);
        var deep = new DBusVariant("i", 1);
        for (int i = 0; i < 40; i++) deep = new DBusVariant("v", deep);
        var nested = new DBusMessage { Type = DBusMessageType.Signal, Path = "/a", Interface = "a.b", Member = "C", Signature = "v", Body = [deep] }.Encode();
        var endpoints = DBusConnection.Endpoints("unix:path=/run/user/1000/bus;tcp:host=x;unix:abstract=/tmp/dbus-a%2Cb,guid=1").ToList();
        check("D-Bus wire: decodes big-endian, unescapes Unix endpoints, and refuses unbalanced/truncated/deeply-nested messages",
            reply is { Type: DBusMessageType.MethodReturn, ReplySerial: 3, Serial: 9 } && (uint)reply.Body[0] == 42
            && endpoints.Count == 2 && endpoints[0].ToString() == "/run/user/1000/bus" && endpoints[1].ToString()!.Contains("/tmp/dbus-a,b", StringComparison.Ordinal)
            && Throws<InvalidDataException>(() => DBusSignatures.Split("a{sv").ToList())
            && Throws<InvalidDataException>(() => DBusMessage.Decode(bytes.AsSpan(0, bytes.Length - 5)))
            && Throws<InvalidDataException>(() => DBusMessage.Decode(nested)));
    }

    private static DBusMessage Call(string member, string signature = "", object[]? body = null, string @interface = FreedesktopNotifications.Interface, byte flags = 0)
        => new() { Type = DBusMessageType.MethodCall, Path = FreedesktopNotifications.Path, Interface = @interface, Member = member, Signature = signature, Body = body ?? [], Serial = 5, Sender = ":1.9", Flags = flags };

    private static void Server(Action<string, bool> check)
    {
        var server = new NotificationServer("1.2.0", () => "abc");
        var caps = server.Handle(Call("GetCapabilities"));
        var first = server.Handle(Call("Notify", FreedesktopNotifications.NotifySignature, NotifyBody()));
        var notice = first.ToBrimDeck.Single();
        var replaced = server.Handle(Call("Notify", FreedesktopNotifications.NotifySignature, NotifyBody(replaces: 1, summary: "Build 2")));
        var unknown = server.Handle(Call("Notify", FreedesktopNotifications.NotifySignature, NotifyBody(replaces: 77)));
        var close = server.Handle(Call("CloseNotification", "u", [1u]));
        var closeTwice = server.Handle(Call("CloseNotification", "u", [1u]));
        var action = server.ActionInvoked(2, "retry");
        check("D-Bus Server: handles GetCapabilities, Notify/replace/CloseNotification, and ActionInvoked lifecycle",
            caps.Bus is [{ Type: DBusMessageType.MethodReturn } r] && ((IEnumerable<object>)r.Body[0]).Cast<string>().SequenceEqual(["body", "body-markup", "actions"])
            && first.Bus.Single().Body[0] is 1u && notice is { NativeId: "1", Title: "Build", Body: "All tests & checks passed", Priority: "high", Category: "success", Progress: .4, Origin: "dbus" }
            && replaced.Bus.Single().Body[0] is 1u && unknown.Bus.Single().Body[0] is 2u
            && close.Bus.Count == 2 && (uint)close.Bus[1].Body[1] == FreedesktopNotifications.ClosedByCall && close.ToBrimDeck.Single() is { Type: NoticeTypes.Close, NativeId: "1" }
            && closeTwice.Bus.Count == 1
            && action.Count == 2 && (string)action[0].Body[1] == "retry" && server.ActionInvoked(2, "retry").Count == 0);

        var bad = NotifyBody(); bad[1] = "not a number";
        check("D-Bus Server: handles Introspect/Ping/NoReply/Signals and returns proper D-Bus errors for invalid calls",
            server.Handle(Call("Introspect", @interface: "org.freedesktop.DBus.Introspectable")).Bus.Single().Body[0] is string xml && xml.Contains("Notify", StringComparison.Ordinal)
            && server.Handle(Call("Ping", @interface: "org.freedesktop.DBus.Peer")).Bus.Single().Type == DBusMessageType.MethodReturn
            && server.Handle(Call("GetCapabilities", flags: DBusMessage.NoReplyExpected)).Bus.Count == 0
            && server.Handle(new DBusMessage { Type = DBusMessageType.Signal, Member = "Notify" }) == ServiceOutput.None
            && server.Handle(Call("Explode")).Bus.Single().ErrorName == "org.freedesktop.DBus.Error.UnknownMethod"
            && server.Handle(Call("Notify", "s", ["x"])).Bus.Single().Type == DBusMessageType.Error
            && server.Handle(Call("Notify", FreedesktopNotifications.NotifySignature, bad)).Bus.Single().ErrorName == "org.freedesktop.DBus.Error.InvalidArgs");
    }

    private static void MonitorAndMarkup(Action<string, bool> check)
    {
        var monitor = new NotificationMonitor { Owner = ":1.5" };
        var now = DateTimeOffset.UtcNow;
        var call = Call("Notify", FreedesktopNotifications.NotifySignature, NotifyBody()); call.Sender = ":1.20"; call.Serial = 11;
        var stranger = new DBusMessage { Type = DBusMessageType.MethodReturn, Sender = ":1.99", Destination = ":1.20", ReplySerial = 11, Signature = "u", Body = [5u] };
        var answer = new DBusMessage { Type = DBusMessageType.MethodReturn, Sender = ":1.5", Destination = ":1.20", ReplySerial = 11, Signature = "u", Body = [5u] };
        var replacement = Call("Notify", FreedesktopNotifications.NotifySignature, NotifyBody(replaces: 5)); replacement.Sender = ":1.20";
        var lost = Call("Notify", FreedesktopNotifications.NotifySignature, NotifyBody()); lost.Sender = ":1.21"; lost.Serial = 3;
        var closed = new DBusMessage { Type = DBusMessageType.Signal, Sender = ":1.5", Interface = FreedesktopNotifications.Interface, Member = "NotificationClosed", Signature = "uu", Body = [5u, 2u] };
        bool heldAndMatched = monitor.Observe(call, now).Count == 0 && monitor.Observe(stranger, now).Count == 0
            && monitor.Observe(answer, now) is [{ NativeId: "5", Session: "monitor", Actions: null }]
            && monitor.Observe(replacement, now) is [{ NativeId: "5" }];
        monitor.Observe(lost, now);
        check("D-Bus Monitor: pairs owner replies, flushes unanswered calls after patience, and forwards close signals",
            heldAndMatched && monitor.Flush(now + TimeSpan.FromSeconds(1)).Count == 0
            && monitor.Flush(now + NotificationMonitor.Patience) is [{ NativeId: null }]
            && monitor.Observe(closed, now) is [{ Type: NoticeTypes.Close, NativeId: "5", Reason: 2 }]
            && NotificationMonitor.ReplyRule(":1.5") == "type='method_return',sender=':1.5'");

        var low = FreedesktopNotifications.ToNotice(NotifyBody(hints: new() { ["urgency"] = new DBusVariant("y", (byte)0), ["value"] = new DBusVariant("i", 400) }, actions: new List<object> { "only-key" }), 3);
        check("D-Bus Markup: strips markup keeping plain text, maps categories, and handles low urgency/out-of-range/odd actions",
            FreedesktopNotifications.PlainText("<b>Hi</b> &lt;you&gt;<br/>next <a href=\"x\">link</a>") == "Hi <you>\nnext link"
            && FreedesktopNotifications.PlainText("a < b") == "a < b"
            && FreedesktopNotifications.CategoryOf("im.received") == "message" && FreedesktopNotifications.CategoryOf("network.error") == "error"
            && FreedesktopNotifications.CategoryOf("transfer") == "task" && FreedesktopNotifications.CategoryOf(null) is null
            && low is { Priority: "low", Progress: null, Actions: null });
    }

    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; } catch (T) { return true; }
    }
    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; } catch (T) { return true; }
    }
}
