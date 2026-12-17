using System.Text;
using BrimDeck.Protocol;
using BrimDeck.Protocol.DBus;

// D-Bus message limits, service sessions and recovery when a reader fails.
internal static class NoticeDBusTests
{
    internal static async Task Run(Action<string, bool> check)
    {
        ValueBudget(check);
        Sessions(check);
        MonitorWake(check);
        LongNotices(check);
        AgentRequests(check);
        await OversizedMessages(check);
        await BoundedErrorLines(check);
    }

    // sec-M3: a message of many small values is refused instead of turned into many objects.
    private static void ValueBudget(Action<string, bool> check)
    {
        DBusMessage Shorts(int count) => DBusMessage.Signal("/x", "x.y", "Z", "aq", Enumerable.Range(0, count).Select(i => (object)(ushort)i).ToList());
        check("D-Bus value budget refuses 70k values and counts per message",
            Throws<InvalidDataException>(() => DBusMessage.Decode(Shorts(70_000).Encode()))
            && DBusMessage.Decode(Shorts(1000).Encode()).Body is [List<object> { Count: 1000 }]
            && DBusMessage.Decode(Shorts(40_000).Encode()).Body is [List<object> { Count: 40_000 }]
            && DBusMessage.Decode(Shorts(40_000).Encode()).Body is [List<object> { Count: 40_000 }]);
    }

    private static DBusMessage DesktopNotify(uint replaces = 0, string sender = ":1.7", uint serial = 4) => new()
    {
        Type = DBusMessageType.MethodCall, Serial = serial, Sender = sender, Destination = FreedesktopNotifications.Name, Path = FreedesktopNotifications.Path,
        Interface = FreedesktopNotifications.Interface, Member = "Notify", Signature = FreedesktopNotifications.NotifySignature,
        Body = ["app", replaces, "", "Title", "Body", new List<object>(), new Dictionary<object, object>(), -1]
    };

    // core-H2: a new run of the agent hands out id 1 again, under a session of its own.
    private static void Sessions(Action<string, bool> check)
    {
        var earlier = new NotificationServer("1", session: "server-aaaa").Handle(DesktopNotify()).ToBrimDeck.Single();
        var later = new NotificationServer("1", session: "server-bbbb").Handle(DesktopNotify()).ToBrimDeck.Single();
        var server = new NotificationServer("1", session: "server-cccc");
        uint id = (uint)server.Handle(DesktopNotify()).Bus[0].Body[0];
        var close = new DBusMessage { Type = DBusMessageType.MethodCall, Serial = 9, Sender = ":1.7", Interface = FreedesktopNotifications.Interface, Member = "CloseNotification", Signature = "u", Body = [id] };
        var monitor = new NotificationMonitor { Owner = ":1.3", Session = "monitor-dddd" };
        check("D-Bus server and monitor tag notices and closes with session (defaulting to server)",
            earlier.NativeId == later.NativeId && earlier.Session == "server-aaaa" && later.Session == "server-bbbb"
            && server.Handle(close).ToBrimDeck.Single() is { Type: NoticeTypes.Close, Session: "server-cccc" }
            && new NotificationServer("1").Handle(DesktopNotify()).ToBrimDeck.Single().Session == "server"
            && monitor.Observe(DesktopNotify(replaces: 5), DateTimeOffset.UnixEpoch).Single().Session == "monitor-dddd");
    }

    // perf-12: the monitor says when it next needs to pass on a held call, and nothing while none is held.
    private static void MonitorWake(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        var monitor = new NotificationMonitor { Owner = ":1.3" };
        bool idle = monitor.NextDue is null;
        monitor.Observe(DesktopNotify(), now);
        bool held = monitor.NextDue == now + NotificationMonitor.Patience;
        var reply = new DBusMessage { Type = DBusMessageType.MethodReturn, Sender = ":1.3", Destination = ":1.7", ReplySerial = 4, Signature = "u", Body = [12u] };
        bool answered = monitor.Observe(reply, now).Single().NativeId == "12" && monitor.NextDue is null;
        monitor.Observe(DesktopNotify(serial: 5), now);
        check("Monitor schedules wake-up for held call, delivers on reply, and flushes unanswered call at Patience",
            idle && held && answered && monitor.Flush(now + NotificationMonitor.Patience) is [{ NativeId: null }] && monitor.NextDue is null);
    }

    // sec-L3: a desktop notice too long for a frame is cut, not lost.
    private static void LongNotices(Action<string, bool> check)
    {
        var actions = Enumerable.Range(0, 40).SelectMany(i => new object[] { "key" + i, new string('l', 500) }).ToList();
        var body = new object[] { new string('a', 5000), 0u, new string('/', 5000), new string('t', 100_000), new string('中', 100_000), actions, new Dictionary<object, object>(), -1 };
        var notice = FreedesktopNotifications.ToNotice(body, 1);
        check("Long D-Bus notice is clipped to protocol limits and fits in one frame",
            notice.Title!.Length == NoticeProtocol.MaxTitle && notice.Body!.Length == NoticeProtocol.MaxBody && notice.AppName!.Length == NoticeProtocol.MaxField
            && notice.Icon!.Length == 1024 && notice.Actions!.Count == NoticeProtocol.MaxActions && notice.Actions.All(a => a.Label.Length == 64)
            && NoticeProtocol.Serialize(notice).Length <= NoticeProtocol.MaxFrame);
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static void AgentRequests(Action<string, bool> check)
    {
        var action = NoticeProtocol.ToAgent(NoticeTypes.Action, "wsl:Ubuntu-24.04:server-1a2b3c:12", "default");
        var json = NoticeProtocol.Deserialize(NoticeProtocol.Serialize(action!));
        check("ToAgent parses WSL session/id keys, rejects non-D-Bus keys, and round-trips session over wire",
            action is { Type: NoticeTypes.Action, Session: "server-1a2b3c", NativeId: "12", ActionKey: "default" }
            && NoticeProtocol.ToAgent(NoticeTypes.Dismissed, "wsl:Debian:monitor-ff:3") is { Session: "monitor-ff", NativeId: "3", ActionKey: null }
            && NoticeProtocol.ToAgent(NoticeTypes.Dismissed, "wsl:Debian::3") is { Session: null, NativeId: "3" }
            && NoticeProtocol.ToAgent(NoticeTypes.Action, "wsl:Debian:server-a:abc") is null && NoticeProtocol.ToAgent(NoticeTypes.Action, "windows:App") is null
            && NoticeProtocol.ToAgent(NoticeTypes.Action, "wsl:7") is null && NoticeProtocol.ToAgent(NoticeTypes.Action, "cli:x:y:1") is null
            && json is { Session: "server-1a2b3c", NativeId: "12" });

        var server = new NotificationServer("1", session: "server-new");
        uint id = (uint)server.Handle(Notify()).Bus[0].Body[0];
        check("NotificationServer routes requests for current or absent session and rejects stale session",
            server.Addresses(new NoticeMessage { Type = NoticeTypes.Action, Session = "server-new", NativeId = "1" })
            && !server.Addresses(new NoticeMessage { Type = NoticeTypes.Action, Session = "server-old", NativeId = id.ToString() })
            && server.Addresses(new NoticeMessage { Type = NoticeTypes.Dismissed, NativeId = "1" }));
    }

    private static DBusMessage Notify(object[]? actions = null, Dictionary<object, object>? hints = null, string body = "Body", uint serial = 4) => new()
    {
        Type = DBusMessageType.MethodCall, Serial = serial, Sender = ":1.7", Destination = FreedesktopNotifications.Name, Path = FreedesktopNotifications.Path,
        Interface = FreedesktopNotifications.Interface, Member = "Notify", Signature = FreedesktopNotifications.NotifySignature,
        Body = ["app", 0u, "", "Title", body, (actions ?? []).ToList(), hints ?? new Dictionary<object, object>(), 5000]
    };

    private static object Image(int bytes) => new DBusVariant("(iiibiiay)", new object[] { 512, 512, 2048, true, 8, 4, new byte[bytes] });

    private static async Task<(byte[]? Slim, DBusMessage? Header, bool NextIntact)> ReadOversized(DBusMessage message, int limit)
    {
        var bytes = message.Encode();
        var next = DBusMessage.Signal("/x", "x.y", "After", "s", "next").Encode();
        using var stream = new MemoryStream([.. bytes, .. next]);
        var start = new byte[16];
        stream.ReadExactly(start);
        var (slim, header) = await DBusOversized.ReadAsync(stream, start, DBusMessage.TotalLength(start), limit);
        var rest = new byte[next.Length];
        stream.ReadExactly(rest);
        return (slim, header, DBusMessage.Decode(rest) is { Member: "After", Body: ["next"] } && stream.Position == stream.Length);
    }

    // C-L6: a notification too large because of its image keeps everything but the image; one too large without it gets LimitsExceeded.
    private static async Task OversizedMessages(Action<string, bool> check)
    {
        var hints = new Dictionary<object, object> { ["image-data"] = Image(4 * 1024 * 1024 + 3), ["urgency"] = new DBusVariant("y", (byte)2), ["category"] = new DBusVariant("s", "im") };
        var big = Notify(["default", "Open"], hints);
        var (slim, header, intact) = await ReadOversized(big, DBusConnection.MaxMessage);
        var message = DBusMessage.Decode(slim!);
        var kept = (Dictionary<object, object>)message.Body[6];
        var notice = new NotificationServer("1").Handle(message);

        var nested = new Dictionary<object, object>
        {
            ["a"] = new DBusVariant("aay", new List<object> { new byte[100_001], new byte[5], new byte[200_002] }),
            ["b"] = new DBusVariant("(yay)", new object[] { (byte)1, new byte[70_000] }), ["c"] = new DBusVariant("x", 42L)
        };
        var (nestedSlim, _, nestedIntact) = await ReadOversized(Notify(hints: nested), 64 * 1024);
        var nestedKept = nestedSlim is null ? null : (Dictionary<object, object>)DBusMessage.Decode(nestedSlim).Body[6];
        var arrays = (nestedKept?["a"] as DBusVariant)?.Value as List<object>;
        var pair = (nestedKept?["b"] as DBusVariant)?.Value as object[];
        check("Oversized D-Bus messages strip large image/nested byte arrays while preserving alignment, fields, and stream framing",
            big.Encode().Length > DBusConnection.MaxMessage && slim is not null && slim.Length < 64 * 1024
            && header is { Member: "Notify", Serial: 4, Sender: ":1.7" } && intact
            && message.Body is ["app", 0u, "", "Title", "Body", List<object> { Count: 2 }, _, 5000]
            && kept["urgency"] is DBusVariant { Value: (byte)2 } && kept["category"] is DBusVariant { Value: "im" }
            && kept["image-data"] is DBusVariant { Value: object[] { Length: 7 } fields } && fields[6] is byte[] { Length: 3 }
            && notice.ToBrimDeck is [{ Title: "Title" }] && notice.Bus is [{ Type: DBusMessageType.MethodReturn, ReplySerial: 4 }]
            && nestedIntact && arrays is { Count: 3 } && arrays.Cast<byte[]>().Select(bytes => bytes.Length).SequenceEqual([1, 5, 2])
            && pair is { Length: 2 } && pair[0] is (byte)1 && pair[1] is byte[] { Length: 0 } && nestedKept!["c"] is DBusVariant { Value: 42L });

        var huge = Notify(body: new string('x', 3 * 1024 * 1024), serial: 9);
        var (none, hugeHeader, hugeIntact) = await ReadOversized(huge, DBusConnection.MaxMessage);
        hugeHeader!.Oversized = true;
        var refused = new NotificationServer("1").Handle(hugeHeader);
        hugeHeader.Flags = DBusMessage.NoReplyExpected;
        var monitor = new NotificationMonitor { Owner = ":1.3" };

        var truncated = big.Encode()[..(DBusConnection.MaxMessage + 100)];
        var cut = new MemoryStream(truncated);
        var first = new byte[16];
        cut.ReadExactly(first);
        bool ended = false;
        try { await DBusOversized.ReadAsync(cut, first, DBusMessage.TotalLength(first), DBusConnection.MaxMessage); }
        catch (EndOfStreamException) { ended = true; }
        check("Unstrippable oversized message returns LimitsExceeded (silent if NoReplyExpected), monitor ignores it, and EOF throws",
            none is null && hugeHeader is { Serial: 9, Sender: ":1.7", Body: [] } && hugeIntact
            && refused.ToBrimDeck.Count == 0 && refused.Bus is [{ Type: DBusMessageType.Error, ErrorName: DBusConnection.LimitsExceeded, ReplySerial: 9, Destination: ":1.7" }]
            && new NotificationServer("1").Handle(hugeHeader).Bus.Count == 0
            && monitor.Observe(hugeHeader, DateTimeOffset.UnixEpoch).Count == 0 && monitor.NextDue is null
            && ended);
    }

    // S8: a line without end is held to the bound; lines are passed on as they end.
    private static async Task BoundedErrorLines(Action<string, bool> check)
    {
        var lines = new List<string>();
        var text = "first\r\n\n  \nsecond 中文\n" + new string('x', 5_000_000);
        await BoundedLines.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 200, lines.Add);
        await BoundedLines.ReadAsync(new FailingStream(), 200, lines.Add);
        check("BoundedLines skips blanks, clips endless line to bound, and stops quietly on stream failure",
            lines.Count == 3 && lines[0] == "first" && lines[1] == "second 中文" && lines[2] == new string('x', 200));
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("gone");
    }
}
