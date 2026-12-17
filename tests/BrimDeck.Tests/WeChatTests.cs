using System.Buffers.Binary;
using BrimDeck.Core.Notices;

// WeChat message reading: PE accessibility-gate scan (WeChatGateScan), UIA row parsing (WeChatRows),
// diffing & open-chat flash confirmation (WeChatWatch), and flash-to-content replacement (WeChatPlainNotices, aca35f0a).
internal static class WeChatTests
{
    public static void Run(Action<string, bool> check)
    {
        Scan(check);
        Rows(check);
        Watch(check);
    }

    private const uint TextRva = 0x1000, RdataRva = 0x200000, DataRva = 0x300000;
    private static byte[] Image(int textSize, Action<byte[], uint> text, Action<byte[]>? rdata = null, bool pe32Plus = true)
    {
        const int headers = 0x400, dataSize = 0x200;
        var image = new byte[headers + textSize + dataSize * 2];
        image[0] = (byte)'M'; image[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x86), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x94), 0xF0);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x98), (ushort)(pe32Plus ? 0x20B : 0x10B));
        void Section(int index, uint rva, int size, int at, uint flags)
        {
            var row = image.AsSpan(0x80 + 24 + 0xF0 + index * 40);
            BinaryPrimitives.WriteUInt32LittleEndian(row[8..], (uint)size); BinaryPrimitives.WriteUInt32LittleEndian(row[12..], rva);
            BinaryPrimitives.WriteUInt32LittleEndian(row[16..], (uint)size); BinaryPrimitives.WriteUInt32LittleEndian(row[20..], (uint)at);
            BinaryPrimitives.WriteUInt32LittleEndian(row[36..], flags);
        }
        Section(0, TextRva, textSize, headers, 0x60000020);
        Section(1, RdataRva, dataSize, headers + textSize, 0x40000040);
        Section(2, DataRva, dataSize, headers + textSize + dataSize, 0xC0000040);
        var code = new byte[textSize];
        text(code, TextRva);
        code.CopyTo(image, headers);
        var words = new byte[dataSize];
        (rdata ?? (bytes => "qt.accessibility.core"u8.CopyTo(bytes.AsSpan(0x10))))(words);
        words.CopyTo(image, headers + textSize);
        return image;
    }

    private static void Shape(byte[] code, int at, uint flagRva)
    {
        byte[] shape = [0x48, 0x85, 0xC9, 0x0F, 0x84, 1, 2, 3, 4, 0x80, 0x3D, 0, 0, 0, 0, 0x00, 0x0F, 0x84];
        shape.CopyTo(code, at);
        BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at + 11), (int)(flagRva - (TextRva + (uint)at + 9 + 7)));
    }

    private static void Use(byte[] code, int at)
    {
        code[at] = 0x48; code[at + 1] = 0x8D; code[at + 2] = 0x0D;
        BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at + 3), (int)(RdataRva + 0x10 - (TextRva + (uint)at + 7)));
    }

    private static IReadOnlyList<WeChatGateSite> Sites(byte[] image) => WeChatGateScan.Sites(new MemoryStream(image));

    private static void Scan(Action<string, bool> check)
    {
        byte[] code = [0x48, 0x85, 0xC9, 0x0F, 0x84, 0, 0, 0, 0, 0x80, 0x3D, 0x10, 0, 0, 0, 0x00, 0x0F, 0x84];
        bool shapeOk = WeChatGateScan.IsShape(code, out long target) && target == 9 + 7 + 0x10 && !WeChatGateScan.IsShape(code.AsSpan(0, 17), out _);
        code[15] = 1;
        var one = Sites(Image(0x4000, (t, _) => { Use(t, 0x100); Shape(t, 0x140, DataRva + 0x20); }));
        var far = Sites(Image(0x60000, (t, _) => { Use(t, 0x100); Shape(t, 0x50000, DataRva + 0x30); Shape(t, 0x200, DataRva + 0x20); }));
        var none = Sites(Image(0x4000, (t, _) => Shape(t, 0x140, DataRva + 0x20), rdata: _ => { }));
        check("WeChat scan: validates instruction shape, prioritizes site near string ref, and falls back when string absent",
            shapeOk && !WeChatGateScan.IsShape(code, out _)
            && one is [var s] && s == new WeChatGateSite(TextRva + 0x140, DataRva + 0x20)
            && far is [{ Flag: DataRva + 0x20 }] && none is [{ Flag: DataRva + 0x20 }]);

        var crossing = Sites(Image(0x200000, (t, _) => { Use(t, 0x100000 - 3); Shape(t, 0x100000 - 9, DataRva + 0x20); Shape(t, 0x100000 + 0x40, DataRva + 0x28); }));
        var many = Sites(Image(0x4000, (t, _) => { Use(t, 0x100); for (int i = 0; i < 8; i++) Shape(t, 0x200 + i * 0x40, DataRva + 0x20 + (uint)i); }));
        var twice = Sites(Image(0x4000, (t, _) => { Use(t, 0x100); Shape(t, 0x200, DataRva + 0x20); Shape(t, 0x300, DataRva + 0x20); }));
        check("WeChat scan: rejects read-only/unmapped/32-bit/non-PE images, handles 1 MiB chunk boundaries, dedups, and caps at MaxSites",
            Sites(Image(0x4000, (t, _) => { Use(t, 0x100); Shape(t, 0x140, RdataRva + 0x40); })).Count == 0
            && Sites(Image(0x4000, (t, _) => { Use(t, 0x100); Shape(t, 0x140, 0x900000); })).Count == 0
            && Sites(Image(0x4000, (t, _) => { Use(t, 0x100); Shape(t, 0x140, DataRva + 0x20); }, pe32Plus: false)).Count == 0
            && Sites([]).Count == 0 && Sites("MZ"u8.ToArray()).Count == 0
            && crossing.Count(site => site.Flag == DataRva + 0x20) == 1 && crossing.Any(site => site.Flag == DataRva + 0x28)
            && many.Count == WeChatGateScan.MaxSites && many[0].Flag == DataRva + 0x20 && twice.Count == 1);
    }

    private static WeChatRow? Row(string name, string text, bool selected = false) => WeChatRows.Parse(WeChatRows.IdPrefix + name, text, selected);

    private static void Rows(Action<string, bool> check)
    {
        check("WeChat rows: parses 1:1, unread counts/cap, multiline, mentions, muted, pinned, dates, folders, and invalid rows",
            Row("小林", "小林\n下午开会吗？\n12:41\n") is { Name: "小林", Unread: 0, Summary: "下午开会吗？", Time: "12:41", Muted: false }
            && Row("新闻", "新闻\n[3条] \n第一行\n第二行\n18:30\n消息免打扰\n") is { Unread: 3, Summary: "第一行 第二行", Time: "18:30", Muted: true }
            && Row("微信团队", "微信团队\n已置顶\n\n\n") is { Unread: 0, Summary: "", Time: "" }
            && Row("a", "a\n12:30\n12:41\n") is { Summary: "12:30", Time: "12:41" }
            && Row("群", "群\n[99+条] 小林: 好\n10:00\n") is { Unread: WeChatRows.UnreadCap }
            && Row("群", "群\n[有人@我] [2条] 小林: 看一下\n10:00\n") is { Unread: 2, MentionsMe: true, Summary: "[有人@我] 小林: 看一下" }
            && Row("a", "a\n[图片]\n10:00\n") is { Unread: 0, Summary: "[图片]" }
            && Row("公众号", "公众号\n某号: 标题\n10:00\n") is { Folder: true }
            && WeChatRows.Parse("search_item_1", "x\ny\n", false) is null && WeChatRows.Parse(null, "a\n", false) is null);

        var noon = new DateTime(2026, 11, 24, 12, 0, 30);
        check("WeChat JustNow & ChatOf: handles 2-minute window across midnight and extracts chat name from content notices only",
            WeChatRows.JustNow("12:00", noon) && WeChatRows.JustNow("11:58", noon) && !WeChatRows.JustNow("11:57", noon)
            && WeChatRows.JustNow("23:59", new DateTime(2026, 11, 24, 0, 0, 5)) && WeChatRows.JustNow("0:01", new DateTime(2026, 11, 24, 23, 59, 50))
            && !WeChatRows.JustNow("昨天", noon)
            && WeChatRows.ChatOf(new Notice { AppKey = WeChatRows.AppKey, InstanceKey = "wechat:1:0:小林", Title = "小林" }) == "小林"
            && WeChatRows.ChatOf(new Notice { AppKey = WeChatRows.AppKey, InstanceKey = "flash:wechat:1", Title = "微信" }) is null);

        // Several WeChats at once: the process a message was read from is in its key, and decides its conversation.
        Notice Read(int account, string chat) => new()
        {
            AppKey = WeChatRows.AppKey, AppName = "微信", Origin = NoticeOrigin.Windows, Title = chat,
            InstanceKey = WeChatRows.Key(account, noon.Ticks, 0, chat)
        };
        var first = new WeChatWatch("微信", 4242);
        first.Observe([R("小林", 0, "早")], false, false, noon);
        var told = first.Observe([R("小林", 1, "在吗")], false, false, noon).Incoming;
        bool Together(Notice a, Notice b) => NoticeConversations.Key(a) == NoticeConversations.Key(b);
        check("WeChat accounts: keys carry the WeChat's process, old keys read as none, and each WeChat's chat is its own conversation",
            told.Count == 1 && told[0].InstanceKey.StartsWith("wechat:p4242:", StringComparison.Ordinal)
            && WeChatRows.AccountOf(Read(4242, "小林:晚饭")) == 4242 && WeChatRows.ChatOf(Read(4242, "小林:晚饭")) == "小林:晚饭"
            && WeChatRows.AccountOf(new Notice { AppKey = WeChatRows.AppKey, InstanceKey = "wechat:1:0:小林", Title = "小林" }) == 0
            && WeChatRows.AccountOf(new Notice { AppKey = WeChatRows.AppKey, InstanceKey = "flash:wechat:p1:1", Title = "微信" }) == 0
            && Together(Read(4242, "小林"), Read(4242, "小林")) && !Together(Read(4242, "小林"), Read(5151, "小林")));
    }

    private static WeChatRow R(string name, int unread, string summary, string time = "12:00", bool muted = false, bool mention = false, bool selected = false)
        => new(name, unread, summary, time, muted, mention, selected);

    private static void Watch(Action<string, bool> check)
    {
        var at = new DateTime(2026, 11, 24, 12, 0, 0);
        WeChatWatch Primed(params WeChatRow[] rows) { var watch = new WeChatWatch("微信"); watch.Observe(rows, false, false, at); return watch; }

        var watch = Primed(R("小林", 0, "好的"));
        var one = watch.Observe([R("小林", 1, "一")], false, false, at.AddSeconds(2));
        var two = watch.Observe([R("小林", 2, "二")], false, false, at.AddSeconds(4));
        var steady = watch.Observe([R("小林", 2, "二")], false, false, at.AddSeconds(6));
        var read = watch.Observe([R("小林", 0, "二")], false, false, at.AddSeconds(8));
        var readAgain = watch.Observe([R("小林", 0, "二")], false, false, at.AddSeconds(10));
        check("WeChat watch: primes first read, emits distinct notices per unread increment, and marks read once when cleared",
            new WeChatWatch("微信").Observe([R("小林", 2, "在吗")], false, false, at) is { Incoming.Count: 0, Read.Count: 0 }
            && one.Incoming is [{ Title: "小林", Body: "一" }] && two.Incoming is [{ Body: "二" }]
            && one.Incoming[0].InstanceKey != two.Incoming[0].InstanceKey && steady is { Incoming.Count: 0, Read.Count: 0 }
            && read.Read.Count == 2 && read.Read.Contains(one.Incoming[0].InstanceKey) && readAgain.Read.Count == 0);

        var inside = Primed(R("小林", 0, "好的"));
        inside.Observe([R("小林", 1, "在吗")], false, true, at.AddSeconds(2));
        var scrolled = Primed(R("小林", 1, "一"), R("老王", 0, "x"));
        scrolled.Observe([R("老王", 0, "x")], false, false, at.AddSeconds(2));
        check("WeChat watch filters: ignores own/muted/folder/in-WeChat/old-scrolled rows while keeping muted-@me, new-in-view, and UnreadCap changes",
            Primed(R("小林", 0, "好的")).Observe([R("小林", 0, "我发的", "12:01")], false, false, at.AddSeconds(2)).Incoming.Count == 0
            && Primed(R("群", 3, "a", muted: true)).Observe([R("群", 4, "b", muted: true)], false, false, at.AddSeconds(2)).Incoming.Count == 0
            && Primed(R("群", 3, "a", muted: true)).Observe([R("群", 4, "[有人@我] 小林: 看", muted: true, mention: true)], false, false, at.AddSeconds(2)).Incoming.Count == 1
            && Primed(R("公众号", 0, "a")).Observe([R("公众号", 1, "b")], false, false, at.AddSeconds(2)).Incoming.Count == 0
            && inside.Observe([R("小林", 1, "在吗")], false, false, at.AddSeconds(4)).Incoming.Count == 0
            && Primed(R("小林", 0, "好的")).Observe([R("老王", 1, "你好", "12:00"), R("小林", 0, "好的")], false, false, at.AddSeconds(2)).Incoming is [{ Title: "老王" }]
            && Primed(R("小林", 0, "好的")).Observe([R("老王", 5, "你好", "09:30"), R("小林", 0, "好的")], false, false, at.AddSeconds(2)).Incoming.Count == 0
            && scrolled.Observe([R("小林", 1, "一"), R("老王", 0, "x")], false, false, at.AddSeconds(4)).Incoming.Count == 0
            && scrolled.Observe([R("小林", 2, "二"), R("老王", 0, "x")], false, false, at.AddSeconds(6)).Incoming.Count == 1
            && Primed(R("群", WeChatRows.UnreadCap, "a")).Observe([R("群", WeChatRows.UnreadCap, "b")], false, false, at.AddSeconds(2)).Incoming.Count == 1);

        var late = Primed(R("小林", 0, "好的", selected: true));
        late.Observe([R("小林", 0, "在吗", "12:01", selected: true)], false, false, at.AddSeconds(2));
        var confirmed = late.Observe([R("小林", 0, "在吗", "12:01", selected: true)], true, false, at.AddSeconds(3));
        var tooLate = Primed(R("小林", 0, "好的", selected: true));
        tooLate.Observe([R("小林", 0, "在吗", "12:01", selected: true)], false, false, at.AddSeconds(2));
        var gone = Primed(R("小林", 0, "好的")); gone.Forget();
        check("WeChat watch open chat & Forget: open chat requires flash within Confirm window, does not self-clear, and Forget re-primes",
            Primed(R("小林", 0, "好的", selected: true)).Observe([R("小林", 0, "在吗", "12:01", selected: true)], false, false, at.AddSeconds(2)).Incoming.Count == 0
            && confirmed.Incoming is [{ Body: "在吗" }] && late.Observe([R("小林", 0, "在吗", "12:01", selected: true)], false, false, at.AddSeconds(4)).Read.Count == 0
            && tooLate.Observe([R("小林", 0, "在吗", "12:01", selected: true)], true, false, at.AddSeconds(2) + WeChatWatch.Confirm + TimeSpan.FromSeconds(1)).Incoming.Count == 0
            && gone.Observe([R("小林", 3, "在吗")], false, false, at.AddSeconds(2)).Incoming.Count == 0
            && gone.Observe([R("小林", 4, "在")], false, false, at.AddSeconds(4)).Incoming.Count == 1);

        // Regression aca35f0a: when scrolled chat list returns to top, content notice replaces prior plain flash notice (unless user opened WeChat).
        NoticeInput Message(string chat) => new() { Origin = NoticeOrigin.Windows, AppKey = WeChatRows.AppKey, AppName = "微信", InstanceKey = WeChatRows.KeyPrefix + chat, Title = chat, Body = "在吗" };
        var plain = new WeChatPlainNotices();
        bool emptyAlone = plain.TakePlace(Message("小林")).Replaces is null;
        plain.Told("flash:1"); plain.Told("flash:1"); plain.Told("flash:2");
        bool replacedOrder = plain.TakePlace(Message("小林")).Replaces == "flash:1" && plain.TakePlace(Message("老王")).Replaces == "flash:2" && plain.TakePlace(Message("群")).Replaces is null;
        plain.Told("flash:3"); plain.Seen();
        check("WeChatPlainNotices (aca35f0a): content notices replace prior plain flash notices FIFO until Seen clears them",
            emptyAlone && replacedOrder && plain.TakePlace(Message("小林")).Replaces is null);
    }
}
