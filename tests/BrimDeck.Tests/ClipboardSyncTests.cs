using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrimDeck.Core.ClipboardSync;

static class ClipboardSyncTests
{
    public static void Run(Action<string, bool> check)
    {
        // Captured protocol timestamp & Snappy overlapping copies.
        check("WeType protobuf timestamp fixture and Snappy overlapping copies decode cleanly",
            WeTypeWire.Parse(Convert.FromHexString("0880d095ffbc31")).GetNumber(1) == 1700000000000
            && Encoding.ASCII.GetString(WeTypeWire.Unsnappy([9, 8, (byte)'a', (byte)'b', (byte)'c', 22, 3, 0])) == "abcabcabc");

        bool snappyRejected = true;
        foreach (byte[] invalid in new byte[][] { [9, 22, 0, 0], [255, 255, 255, 127], [1, 0], [1, 0, 65, 0] })
        {
            bool failed = false;
            try { WeTypeWire.Unsnappy(invalid); } catch (Exception e) when (e is InvalidDataException or OverflowException) { failed = true; }
            snappyRejected &= failed;
        }
        check("WeType rejects malformed Snappy streams", snappyRejected);

        bool protoRejected = true;
        foreach (byte[] invalid in new byte[][] { [10, 255, 127], [8, 128], [0], [15], [8, 255, 255, 255, 255, 255, 255, 255, 255, 255, 2] })
        {
            bool failed = false;
            try { WeTypeWire.Parse(invalid); } catch (Exception e) when (e is InvalidDataException or OverflowException) { failed = true; }
            protoRejected &= failed;
        }
        check("WeType rejects malformed protobuf frames", protoRejected);

        // AES-128 ECB first block from FIPS-197 with full PKCS7 block round-trip.
        var key = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        var plain = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        var encrypted = WeTypeSyncClient.Crypt(key, plain, true);
        check("WeType AES-128 ECB matches FIPS-197 vector and round-trips PKCS7 padding",
            Convert.ToHexString(encrypted[..16]) == "69C4E0D86A7B0430D8CDB78070B4C55A" && encrypted.Length == 32
            && WeTypeSyncClient.Crypt(key, encrypted, false).SequenceEqual(plain));

        string device = WeTypeIdentity.CreateDeviceCode();
        bool oversized = false;
        try { SyncTransport.TextBytes(new string('中', 100000)); } catch (InvalidDataException) { oversized = true; }
        check("WeType device code checksum is valid and SyncTransport enforces UTF-8 byte limit",
            device.Length == 64 && device.StartsWith("AND")
            && device[32..] == Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(device[..32] + "aI0wC6qT1nB3nN5r")))
            && SyncTransport.TextBytes("测试😀").Length == 10 && oversized);

        // Doubao device sync readiness and error codes.
        using var unavailable = JsonDocument.Parse("""[{"is_current_device":true,"sync_enabled":2,"is_support_copy":false},{"is_current_device":false,"sync_enabled":1,"is_support_copy":true}]""");
        using var ready = JsonDocument.Parse("""[{"is_current_device":true,"sync_enabled":1,"is_support_copy":true}]""");
        check("DoubaoDeviceState distinguishes ready vs disabled devices and DoubaoRequestException retains code",
            !DoubaoDeviceState.ParseCurrent(unavailable.RootElement).CanSync
            && DoubaoDeviceState.ParseCurrent(ready.RootElement).CanSync
            && new DoubaoRequestException(900102010).Message.Contains("900102010"));

        bool doubaoInvalidRejected = true;
        foreach (string json in new[] { "[]", "{}", "[{\"is_current_device\":true}]", "[{\"is_current_device\":false,\"sync_enabled\":1,\"is_support_copy\":true}]", "[{\"is_current_device\":true},{\"is_current_device\":true}]" })
        {
            using var data = JsonDocument.Parse(json);
            bool rejected = false;
            try { DoubaoDeviceState.ParseCurrent(data.RootElement); } catch (InvalidDataException) { rejected = true; }
            doubaoInvalidRejected &= rejected;
        }
        check("DoubaoDeviceState rejects missing or ambiguous capability payloads", doubaoInvalidRejected);

        WeTypeFileTests.Run(check);
        CloudContent(check);
        LanRoutes(check);
        LanFramesAsync(check).GetAwaiter().GetResult();
        LanImagesAsync(check).GetAwaiter().GetResult();
        LanPairingTests.RunAsync(check).GetAwaiter().GetResult();
    }

    private static void CloudContent(Action<string, bool> check)
    {
        // NIST SP 800-38A F.5.1 (CTR-AES128) across counter carry.
        var key = Convert.FromHexString("2B7E151628AED2A6ABF7158809CF4F3C");
        var counter = Convert.FromHexString("F0F1F2F3F4F5F6F7F8F9FAFBFCFDFEFF");
        var plain = Convert.FromHexString("6BC1BEE22E409F96E93D7E117393172AAE2D8A571E03AC9C9EB76FAC45AF8E51");
        check("WeType AES-CTR image cipher matches NIST SP 800-38A vector",
            Convert.ToHexString(WeTypeObjects.Counter(key, counter, plain)) == "874D6191B620E3261BEF6864990DB6CE9806F66B7970FDFF8617187BB9FFFDFF");

        byte[] picture = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
        byte[] imageKey = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var sealedPicture = WeTypeObjects.Crypt(imageKey, picture);
        const string address = "https://example-1250000000.cos.ap-guangzhou.myqcloud.com/a/b?sign=x&t=1";
        var reference = WeTypeObjects.ImageReference(address, picture, imageKey);
        using var referenceJson = JsonDocument.Parse(reference);
        var (url, md5, readKey) = WeTypeObjects.ParseImageReference(reference);
        bool mismatch = false;
        try { WeTypeObjects.OpenImage(picture, md5, readKey); } catch (InvalidDataException) { mismatch = true; }
        check("WeType v1 image reference round-trips, verifies checksum, and detects picture magic bytes",
            referenceJson.RootElement.GetProperty("version").GetInt32() == 1
            && url.AbsoluteUri == address && readKey.SequenceEqual(imageKey)
            && WeTypeObjects.OpenImage(sealedPicture, md5, readKey).SequenceEqual(picture) && mismatch
            && SyncTransport.IsPicture(picture) && SyncTransport.IsPicture([0xFF, 0xD8, 0xFF, 0xE0]) && !SyncTransport.IsPicture("GIF89a"u8));

        bool badUrlsRejected = true;
        foreach (string invalid in new[] { "http://a.myqcloud.com/x", "https://myqcloud.com.example.org/x", "https://user@a.myqcloud.com/x", "https://a.myqcloud.com:8443/x", "https://a.myqcloud.com/x#y", "/x" })
        {
            bool rejected = false;
            try { WeTypeObjects.CheckUrl(invalid); } catch (InvalidDataException) { rejected = true; }
            badUrlsRejected &= rejected;
        }
        bool badRefsRejected = true;
        foreach (string invalid in new[] { "{}", "[]", "{\"version\":2,\"path\":\"" + address + "\",\"md5\":\"" + md5 + "\",\"key\":\"AAAAAAAAAAAAAAAAAAAAAA==\"}",
            "{\"version\":1,\"path\":\"" + address + "\",\"md5\":\"zz\",\"key\":\"AAAAAAAAAAAAAAAAAAAAAA==\"}", "{\"version\":1,\"path\":\"" + address + "\",\"md5\":\"" + md5 + "\",\"key\":\"AAAA\"}" })
        {
            bool rejected = false;
            try { WeTypeObjects.ParseImageReference(Encoding.UTF8.GetBytes(invalid)); } catch (InvalidDataException) { rejected = true; }
            badRefsRejected &= rejected;
        }
        check("WeType rejects unsafe object URLs and invalid image references", badUrlsRejected && badRefsRejected);

        using var rich = JsonDocument.Parse("""{"has_content":true,"payload_type":2,"rich_text_payload":{"plain_content":"手机文字\n🙂","formatted_content":"<b>x</b>","embedded_images":[]}}""");
        using var empty = JsonDocument.Parse("""{"has_content":true,"payload_type":2,"rich_text_payload":{"plain_content":""}}""");
        check("Doubao rich text extracts plain text and HTML, returning null when empty",
            DoubaoSyncClient.ReadText(rich.RootElement) == "手机文字\n🙂"
            && DoubaoSyncClient.ReadHtml(rich.RootElement) == "<b>x</b>"
            && DoubaoSyncClient.ReadText(empty.RootElement) is null);

        const string fragment = "<ol><li>一是</li><li>二是 😀</li></ol>";
        string wrapped = ClipboardHtml.Wrap(fragment);
        var wrappedBytes = Encoding.UTF8.GetBytes(wrapped);
        int Offset(string name) => int.Parse(wrapped.AsSpan(wrapped.IndexOf(name) + name.Length, 10));
        string unmarked = wrapped.Replace("<!--StartFragment-->", "<!--XXXXXXXXXXXXX-->").Replace("<!--EndFragment-->", "<!--XXXXXXXXXXX-->");
        check("ClipboardHtml tracks UTF-8 byte offsets and extracts fragments with or without comment markers",
            Encoding.UTF8.GetString(wrappedBytes, Offset("StartFragment:"), Offset("EndFragment:") - Offset("StartFragment:")) == fragment
            && Encoding.UTF8.GetString(wrappedBytes, Offset("StartHTML:"), Offset("EndHTML:") - Offset("StartHTML:")).StartsWith("<html>")
            && Offset("EndHTML:") == wrappedBytes.Length
            && ClipboardHtml.Fragment(wrapped) == fragment
            && ClipboardHtml.Fragment(unmarked) == fragment && ClipboardHtml.Fragment("plain") == "");

        string inline = Convert.ToBase64String(picture);
        using var inlined = JsonDocument.Parse("{\"payload_type\":3,\"image_payload\":[{\"original_image_payload\":\"data:image/png;base64," + inline + "\",\"original_url\":\"https://example.org/unused\"}]}");
        using var fallback = JsonDocument.Parse("{\"payload_type\":3,\"image_payload\":[{\"original_image_payload\":null,\"payload\":\"" + inline + "\"}]}");
        using var linked = JsonDocument.Parse("""{"payload_type":3,"image_payload":[{"original_url":"https://p0-ime-clip-private.byteimg.com/a/b.png?x=1","thumbnail_url":"https://example.org/t"}]}""");
        bool unreadableRejected = true;
        foreach (string json in new[] { """{"payload_type":3}""", """{"image_payload":[]}""", """{"image_payload":[{"original_url":"http://example.org/a.png"}]}""", """{"image_payload":[{"uri":"tos-cn-i-x/abc"}]}""", """{"image_payload":{"original_url":"https://example.org/a"}}""" })
        {
            using var data = JsonDocument.Parse(json);
            unreadableRejected &= DoubaoSyncClient.ReadImage(data.RootElement) is null;
        }
        check("Doubao ReadImage parses inline, fallback, and HTTPS URL images while rejecting malformed/HTTP payloads",
            DoubaoSyncClient.ReadImage(inlined.RootElement) is { Inline: { } bytes, Url: null } && bytes.SequenceEqual(picture)
            && DoubaoSyncClient.ReadImage(fallback.RootElement) is { Inline: { } other } && other.SequenceEqual(picture)
            && DoubaoSyncClient.ReadImage(linked.RootElement) is { Inline: null, Url: { Host: "p0-ime-clip-private.byteimg.com" } }
            && unreadableRejected);

        using var message = JsonDocument.Parse(DoubaoSyncClient.ImageMessage(picture, "image/png", 4, 3));
        var sent = message.RootElement.GetProperty("content").GetProperty("images")[0];
        check("Doubao ImageMessage serializes expected payload schema",
            message.RootElement.GetProperty("payload_type").GetInt32() == 3
            && message.RootElement.GetProperty("content").GetProperty("plain_content").GetString() == ""
            && sent.GetProperty("payload").GetBytesFromBase64().SequenceEqual(picture)
            && sent.GetProperty("uri").GetString() == "" && sent.GetProperty("place_holder").GetString() == ""
            && sent.GetProperty("mime_type").GetString() == "image/png" && sent.GetProperty("width").GetInt32() == 4
            && sent.GetProperty("height").GetInt32() == 3 && sent.GetProperty("file_size").GetInt32() == picture.Length);
    }

    private static async Task LanImagesAsync(Action<string, bool> check)
    {
        byte[] bytes = MakePng(2, 1, [0, 255, 0, 0, 128, 0, 255, 0, 255], metadata: true);
        var png = LanPng.Validate(bytes);
        using var stream = new MemoryStream();
        await LanClipboardLink.WriteTextAsync(stream, "before image", default);
        await LanClipboardLink.WriteImageAsync(stream, png, default);
        await LanClipboardLink.WriteTextAsync(stream, "after image", default);
        stream.Position = 0;
        bool beforeOk = await LanClipboardLink.ReadContentAsync(stream, true, default) is LanClipboardContent.Text("before image");
        long imagePosition = stream.Position;
        bool imageOk = await LanClipboardLink.ReadContentAsync(stream, true, default) is LanClipboardContent.Image(var image) && image.Bytes.SequenceEqual(png.Bytes);
        bool afterOk = await LanClipboardLink.ReadContentAsync(stream, true, default) is LanClipboardContent.Text("after image");
        check("LAN validates PNG, strips metadata, and preserves mixed text/image frames",
            png.Width == 2 && png.Height == 1 && png.Bytes.Length < bytes.Length && beforeOk && imageOk && afterOk);

        stream.Position = imagePosition;
        bool legacyRejected = false;
        try { await LanClipboardLink.ReadTextAsync(stream, default); } catch (InvalidDataException) { legacyRejected = true; }
        using var oversized = new MemoryStream([0x80, 0, 0, 1]);
        bool tooLarge = false;
        try { await LanClipboardLink.ReadContentAsync(oversized, true, default); } catch (InvalidDataException) { tooLarge = true; }
        using var goodbye = new MemoryStream();
        await LanClipboardLink.WriteUnpairedAsync(goodbye, default);
        goodbye.Position = 0;
        bool unpairedOk = await LanClipboardLink.ReadContentAsync(goodbye, true, default) is LanClipboardContent.Unpaired;
        goodbye.Position = 0;
        bool notForText = false;
        try { await LanClipboardLink.ReadContentAsync(goodbye, false, default); } catch (InvalidDataException) { notForText = true; }
        check("LAN enforces text-only frame rejection, length overflow guard, and unpaired frame handling",
            legacyRejected && tooLarge && unpairedOk && notForText);

        byte[] badChecksum = (byte[])bytes.Clone();
        badChecksum[^1] ^= 1;
        bool pngInvalidRejected = true;
        foreach (var invalid in new[]
        {
            MakePng(LanPng.MaxSide + 1, 1, [0]),
            MakePng(8192, 8192, [0]),
            MakePng(1, 1, [0, 1, 2, 3, 4, 5]),
            MakePng(1, 1, [5, 1, 2, 3, 4]),
            badChecksum,
            bytes[..^1],
            new byte[LanPng.MaxBytes + 1]
        })
        {
            bool rejected = false;
            try { LanPng.Validate(invalid); }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { rejected = true; }
            pngInvalidRejected &= rejected;
        }
        check("LAN rejects invalid, oversized, corrupt, or truncated PNG payloads", pngInvalidRejected);
    }

    private static byte[] MakePng(int width, int height, byte[] rows, bool metadata = false)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 6;
        WriteChunk("IHDR"u8, header);
        if (metadata) WriteChunk("tEXt"u8, "Comment\0synthetic"u8);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionMode.Compress, leaveOpen: true)) zlib.Write(rows);
        WriteChunk("IDAT"u8, compressed.ToArray());
        WriteChunk("IEND"u8, []);
        return output.ToArray();

        void WriteChunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            output.Write(number); output.Write(type); output.Write(data);
            uint crc = uint.MaxValue;
            foreach (byte value in type.ToArray().Concat(data.ToArray()))
            {
                crc ^= value;
                for (int i = 0; i < 8; i++) crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320;
            }
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            output.Write(number);
        }
    }

    private static void LanRoutes(Action<string, bool> check)
    {
        var wifi = new LanInterface("Wi-Fi", IPAddress.Parse("192.168.42.6"), 24);
        var ethernet = new LanInterface("Ethernet", IPAddress.Parse("192.168.12.7"), 24);
        var peer = IPAddress.Parse("192.168.42.19");
        var wide = ethernet with { PrefixLength = 16 };
        var otherMatch = wifi with { Name = "Another adapter", Address = IPAddress.Parse("192.168.42.23") };
        check("LAN selects sole host interface, prefers most-specific matching subnet, skips disjoint subnets, and reevaluates on IP change",
            LanNetwork.DefaultHost([wifi]) == wifi && LanNetwork.DefaultHost([ethernet, wifi]) is null
            && LanNetwork.RoutesTo(peer, [ethernet, wifi]).SequenceEqual([wifi.Address])
            && LanNetwork.RoutesTo(peer, [wide, wifi, otherMatch]).SequenceEqual([wifi.Address, otherMatch.Address, wide.Address])
            && LanNetwork.RoutesTo(peer, [ethernet]).Count == 0
            && LanNetwork.RoutesTo(peer, [wifi with { Address = IPAddress.Parse("192.168.55.6") }, otherMatch]).SequenceEqual([otherMatch.Address]));

        var narrow = wifi with { Address = IPAddress.Parse("10.0.0.130"), PrefixLength = 25 };
        check("LAN filters ineligible interfaces (/0, public IPv4, IPv6, loopback) and honors non-octet subnet boundaries",
            LanNetwork.Eligible([wifi with { PrefixLength = 0 }, wifi with { Address = IPAddress.Parse("8.8.8.8") },
                wifi with { Address = IPAddress.IPv6Loopback }, wifi with { Address = IPAddress.Loopback }]).Count == 0
            && LanNetwork.IsOnSubnet(IPAddress.Parse("10.0.0.200"), narrow) && !LanNetwork.IsOnSubnet(IPAddress.Parse("10.0.0.100"), narrow));
    }

    private static async Task LanFramesAsync(Action<string, bool> check)
    {
        using var stream = new MemoryStream();
        await LanClipboardLink.KeepAliveAsync(stream, default);
        await LanClipboardLink.WriteTextAsync(stream, "文字\r\n😀", default);
        stream.Position = 0;
        check("LAN keepalive returns null and text frames preserve Unicode/CRLF",
            await LanClipboardLink.ReadTextAsync(stream, default) is null
            && await LanClipboardLink.ReadTextAsync(stream, default) == "文字\r\n😀");

        bool malformedRejected = true;
        foreach (byte[] invalid in new byte[][] { [0, 4, 0, 1], [255, 255, 255, 255], [0, 0, 0, 1, 255], [0, 0, 0, 2, 65] })
        {
            using var malformed = new MemoryStream(invalid);
            bool rejected = false;
            try { await LanClipboardLink.ReadTextAsync(malformed, default); }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { rejected = true; }
            malformedRejected &= rejected;
        }
        bool oversized = false;
        try { await LanClipboardLink.WriteTextAsync(stream, new string('中', 100000), default); }
        catch (InvalidDataException) { oversized = true; }
        check("LAN rejects malformed inbound frames, oversized outbound text, and non-6-ASCII-digit pairing codes",
            malformedRejected && oversized
            && LanClipboardLink.IsPairingCode("000024")
            && !LanClipboardLink.IsPairingCode("BD-LAN-1.invalid") && !LanClipboardLink.IsPairingCode("１２３４５６"));
    }
}
