using System.Security.Cryptography;
using System.Text;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Reading DingTalk's own store (DingTalkStore): key derivation, WAL frame decryption/streaming/page-size validation, and row parsing.
internal static class NoticeDingTalkTests
{
    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try { Key(check); Log(check); Rows(check); }
        finally { Loc.Use(language); }
    }

    private static void Key(Action<string, bool> check)
    {
        string config = Convert.ToBase64String("""{"salt":"QQQQ","salt_md5":"zz"}"""u8.ToArray());
        check("DingTalk key: derives PBKDF2+MD5 key, parses base64 user_config salt, and extracts account id from logs",
            Encoding.ASCII.GetString(DingTalkStore.Key("123456789012", "abc123")) == "39f1dd89ed89bab7"
            && !DingTalkStore.Key("123456789013", "abc123").SequenceEqual(DingTalkStore.Key("123456789012", "abc123"))
            && DingTalkStore.Salt("  " + config + "\n") == "QQQQ"
            && DingTalkStore.Salt("not base64 at all!") is null && DingTalkStore.Salt(Convert.ToBase64String("{}"u8.ToArray())) is null
            && DingTalkStore.AccountId("x real_uid=2133349068 y") == "2133349068"
            && DingTalkStore.AccountId("myOpenId=987654321098;") == "987654321098" && DingTalkStore.AccountId("&uid=2133349068") is null);
    }

    private static void Log(Action<string, bool> check)
    {
        var key = DingTalkStore.Key("123456789012", "abc123");
        const int size = 512;
        var pages = new byte[2][];
        for (int frame = 0; frame < 2; frame++)
        {
            pages[frame] = new byte[size];
            for (int at = 0; at < size; at++) pages[frame][at] = (byte)(frame * 7 + at);
        }
        var log = Build(pages, size, key);
        var plain = DingTalkStore.DecryptLog((byte[])log.Clone(), key);
        check("DingTalk WAL: decrypts frames and recomputes valid WAL checksums",
            plain.Length == log.Length && plain.AsSpan(32 + 24, size).SequenceEqual(pages[0])
            && plain.AsSpan(32 + 24 + size + 24, size).SequenceEqual(pages[1]) && Checked(plain, size));

        // Regression 200463e5: incremental WAL frame reading across frame boundaries and salt-mismatch rejection.
        void FromLog(long offset, Span<byte> buffer) { buffer.Clear(); if (offset < log.Length) log.AsSpan((int)offset, (int)Math.Min(buffer.Length, log.Length - offset)).CopyTo(buffer); }
        using (var index = DingTalkStore.Log.Index(FromLog, log.Length, key))
        {
            var across = new byte[100];
            var past = new byte[40];
            var restarted = Build(pages, size, key);
            DingTalkStore.WriteBE(restarted, 32 + 8, 0x33333333);
            void FromRestarted(long offset, Span<byte> buffer) => restarted.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            check("DingTalk WAL streaming: reads across frames, zero-pads past EOF, and rejects restarted-salt frames (200463e5)",
                index.Length == log.Length && index.Read(FromLog, across, 32 + 24 + size - 30) && across.AsSpan().SequenceEqual(plain.AsSpan(32 + 24 + size - 30, 100))
                && index.Read(FromLog, past, log.Length - 20) && past.AsSpan(0, 20).SequenceEqual(plain.AsSpan(log.Length - 20)) && past.AsSpan(20).IndexOfAnyExcept((byte)0) < 0
                && !index.Read(FromRestarted, new byte[size], 32 + 24));
        }

        // Regression 975d91ac: WAL page size must be a valid power-of-two SQLite page size (512..65536).
        bool pageSizesOk = new[] { 256, 768, 65536, 65552 }.All(pageSize =>
        {
            var sample = Build([new byte[pageSize]], pageSize, key);
            return DingTalkStore.DecryptLog(sample, key).Length == (pageSize == 65536 ? sample.Length : 32);
        });
        var torn = (byte[])log.Clone(); torn[32 + 24 + size + 24 + 10] ^= 0xFF;
        var cut = DingTalkStore.DecryptLog(torn, key);
        var broken = (byte[])log.Clone(); broken[24] ^= 0xFF;
        check("DingTalk WAL boundaries: validates page sizes (975d91ac), truncates torn frames, and rejects corrupt/short headers",
            pageSizesOk && cut.Length == 32 + 24 + size && Checked(cut, size)
            && DingTalkStore.DecryptLog(broken, key).Length == 32 && DingTalkStore.DecryptLog([1, 2, 3], key).Length == 3);
    }

    private static byte[] Build(byte[][] pages, int size, byte[] key)
    {
        var log = new byte[32 + pages.Length * (24 + size)];
        DingTalkStore.WriteBE(log, 0, 0x377f0683);
        DingTalkStore.WriteBE(log, 4, 3007000);
        DingTalkStore.WriteBE(log, 8, (uint)size);
        DingTalkStore.WriteBE(log, 12, 1);
        DingTalkStore.WriteBE(log, 16, 0x11111111);
        DingTalkStore.WriteBE(log, 20, 0x22222222);
        uint s0 = 0, s1 = 0;
        Sum(log.AsSpan(0, 24), ref s0, ref s1);
        DingTalkStore.WriteBE(log, 24, s0); DingTalkStore.WriteBE(log, 28, s1);
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None; aes.Key = key;
        for (int frame = 0; frame < pages.Length; frame++)
        {
            int at = 32 + frame * (24 + size);
            DingTalkStore.WriteBE(log, at, (uint)(frame + 1));
            DingTalkStore.WriteBE(log, at + 4, (uint)(frame == pages.Length - 1 ? pages.Length : 0));
            DingTalkStore.WriteBE(log, at + 8, 0x11111111);
            DingTalkStore.WriteBE(log, at + 12, 0x22222222);
            aes.EncryptEcb(pages[frame], log.AsSpan(at + 24, size), PaddingMode.None);
            Sum(log.AsSpan(at, 8), ref s0, ref s1);
            Sum(log.AsSpan(at + 24, size), ref s0, ref s1);
            DingTalkStore.WriteBE(log, at + 16, s0); DingTalkStore.WriteBE(log, at + 20, s1);
        }
        return log;
    }

    private static bool Checked(byte[] log, int size)
    {
        uint s0 = 0, s1 = 0;
        Sum(log.AsSpan(0, 24), ref s0, ref s1);
        if (DingTalkStore.ReadBE(log, 24) != s0 || DingTalkStore.ReadBE(log, 28) != s1) return false;
        for (int at = 32; at + 24 + size <= log.Length; at += 24 + size)
        {
            Sum(log.AsSpan(at, 8), ref s0, ref s1);
            Sum(log.AsSpan(at + 24, size), ref s0, ref s1);
            if (DingTalkStore.ReadBE(log, at + 16) != s0 || DingTalkStore.ReadBE(log, at + 20) != s1) return false;
        }
        return true;
    }

    private static void Sum(ReadOnlySpan<byte> data, ref uint s0, ref uint s1)
    {
        for (int at = 0; at + 8 <= data.Length; at += 8)
        {
            s0 += DingTalkStore.ReadBE(data, at) + s1;
            s1 += DingTalkStore.ReadBE(data, at + 4) + s0;
        }
    }

    private const string Me = "2133349068", Them = "7140511142";
    private const long T0 = 1764165000000;

    private static string?[] Row(string cid, string chat, string sender, string contentType, string content, long at, int unread = 1, string atIds = "", string type = "1", string? senderId = null)
        => [cid, chat, sender, contentType, content, at.ToString(), unread.ToString(), atIds, type, senderId ?? Them];

    private static void Rows(Action<string, bool> check)
    {
        var direct = DingTalkStore.Parse(Row("c1", "小林", "小林", "1", """{"text":" 下班了 ","contentType":1}""", T0), Me)!;
        var notice = DingTalkStore.Notice(direct, 0)!;
        var again = DingTalkStore.Notice(DingTalkStore.Parse(Row("c1", "小林", "小林", "1", """{"text":"下班了"}""", T0 + 1000), Me)!, T0);
        var group = DingTalkStore.Parse(Row("c2", "三组", "小林", "1", """{"text":"收到"}""", T0, type: "2"), Me)!;
        var mention = DingTalkStore.Parse(Row("c2", "三组", "小林", "1", """{"text":"看下"}""", T0, atIds: $"[\"{Me}\"]", type: "2"), Me)!;
        var all = DingTalkStore.Parse(Row("c2", "三组", "小林", "1", """{"text":"全体"}""", T0, atIds: "-1", type: "2"), Me)!;
        check("DingTalk rows: parses 1:1/group/@me/@all messages into distinct notices and filters self-sent or stale rows",
            notice is { AppKey: DingTalkStore.AppKey, Title: "小林", Body: "下班了", ReplaceKey: null } && notice.InstanceKey == $"dingtalk:msg:c1:{T0}"
            && again is not null && again.InstanceKey != notice.InstanceKey
            && DingTalkStore.Notice(group, 0) is { Title: "三组", Body: "小林: 收到" }
            && mention.Mentioned && DingTalkStore.Notice(mention, 0) is { Body: "[有人@你] 小林: 看下" } && all.Mentioned
            && DingTalkStore.Notice(DingTalkStore.Parse(Row("c1", "小林", "我", "1", """{"text":"好"}""", T0, senderId: Me), Me)!, 0) is null
            && DingTalkStore.Notice(direct, T0) is null && DingTalkStore.Notice(direct, T0 - 1) is not null);

        Loc.Use(Loc.English);
        bool english = DingTalkStore.Text("2", "{}") == "[Picture]" && DingTalkStore.Notice(mention, 0)!.Body.StartsWith("[Mentioned you]", StringComparison.Ordinal);
        Loc.Use(Loc.Chinese);
        check("DingTalk rows: handles fallback titles, non-text types, malformed rows/JSON, and localization",
            DingTalkStore.Parse(Row("", "小林", "小林", "1", """{"text":"x"}""", T0), Me) is null
            && DingTalkStore.Parse(Row("c1", "小林", "小林", "1", "not json", T0), Me) is null
            && DingTalkStore.Parse(Row("c4", "7140511142", "小林", "1", """{"text":"x"}""", T0), Me) is { Chat: "小林" }
            && DingTalkStore.Notice(DingTalkStore.Parse(Row("c6", "164902", "", "1", """{"text":"x"}""", T0), Me)!, 0) is { Title: "钉钉" }
            && DingTalkStore.Text("2", "{}") == "[图片]" && DingTalkStore.Text("3", "{}") == "[文件]" && DingTalkStore.Text("500", "{}") == "[DING]"
            && DingTalkStore.Text("1101", "{}") == "" && english);
    }
}
