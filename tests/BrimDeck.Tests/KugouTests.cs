using System.Net;
using System.Text;
using BrimDeck.Core;

internal static class KugouTests
{
    internal static async Task Run(Action<string, bool> check)
    {
        Engine(check);
        Profile(check, "KuGou", KugouPatch.Profile, 12233);
        Profile(check, "NetEase", NeteasePatch.Profile, 21631);
        RestartDue(check);
        await LyricsLookup(check);
        await OfflineLookup(check);
    }

    private static void RestartDue(Action<string, bool> check)
    {
        var changed = new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc);
        check("KuGou restarts when libcef is unpatched/partial or when started before the patch write time",
            KugouPatch.RestartDue(LibcefPatchState.Original, false, changed.AddHours(1), changed)
            && KugouPatch.RestartDue(LibcefPatchState.Partial, false, null, changed)
            && KugouPatch.RestartDue(LibcefPatchState.Patched, false, changed.AddMinutes(-5), changed));
        check("KuGou never restarts after quitting/starting post-patch, while connected, stopped, or unsupported (#217)",
            !KugouPatch.RestartDue(LibcefPatchState.Patched, false, changed.AddHours(1), changed)
            && !KugouPatch.RestartDue(LibcefPatchState.Patched, false, changed.AddDays(3), changed)
            && !KugouPatch.RestartDue(LibcefPatchState.Patched, true, changed.AddMinutes(-5), changed)
            && !KugouPatch.RestartDue(LibcefPatchState.Patched, false, null, changed)
            && !KugouPatch.RestartDue(LibcefPatchState.Patched, false, changed.AddMinutes(-5), null)
            && !KugouPatch.RestartDue(LibcefPatchState.Unsupported, false, changed.AddMinutes(-5), changed)
            && !KugouPatch.RestartDue(null, false, changed.AddMinutes(-5), changed));
    }

    private static LibcefPatch H(params (string Prefix, string Original, string Patched, string Suffix)[] sites) => new(12233,
        [.. sites.Select(s => new LibcefPatch.Site(Convert.FromHexString(s.Prefix), Convert.FromHexString(s.Original), Convert.FromHexString(s.Patched), Convert.FromHexString(s.Suffix)))]);
    private static readonly LibcefPatch Sample = H(
        ("1122", "AABBCCDD", "90909090", "3344"), ("5566", "EE01", "9091", "7788"), ("", "FEDCBA98", "11223344", "99"));

    private static SparseStream Library(LibcefPatch patch, bool patched, bool[]? perSite = null)
    {
        var file = new SparseStream(0x10000L * (patch.Sites.Count + 2));
        for (int i = 0; i < patch.Sites.Count; i++)
        { file.Position = 0x10000L * (i + 1); file.Write(patch.Sites[i].Window(perSite?[i] ?? patched)); }
        file.Writes = 0; return file;
    }

    private static void Engine(Action<string, bool> check)
    {
        var library = Library(Sample, false);
        bool orig = Sample.Classify(library) == LibcefPatchState.Original;
        Sample.Write(library, true);
        bool patched = Sample.Classify(library) == LibcefPatchState.Patched && library.Writes == Sample.Sites.Count && library.Equivalent(Library(Sample, true));
        Sample.Write(library, true);
        bool idempotent = library.Writes == Sample.Sites.Count;
        Sample.Write(library, false);
        check("LibcefPatch round-trips Original -> Patched (idempotent) -> Original writing only site cores",
            orig && patched && idempotent && Sample.Classify(library) == LibcefPatchState.Original && library.Equivalent(Library(Sample, false)));

        var partial = Library(Sample, false, [true, false, false]);
        bool isPartial = Sample.Classify(partial) == LibcefPatchState.Partial;
        partial.Writes = 0; Sample.Write(partial, true);
        check("LibcefPatch recognizes Partial builds and writes only remaining original sites",
            isPartial && Sample.Classify(partial) == LibcefPatchState.Patched && partial.Writes == Sample.Sites.Count - 1 && partial.Equivalent(Library(Sample, true)));

        var mixed = Library(Sample, false); mixed.Position = 0x10000L + Sample.Sites[0].Prefix.Length; mixed.Write([0x55]); mixed.Writes = 0;
        bool refused = false;
        try { Sample.Write(mixed, true); } catch (InvalidDataException) { refused = true; }
        check("LibcefPatch classifies empty or unknown builds as Unsupported and refuses writes",
            Sample.Classify(mixed) == LibcefPatchState.Unsupported && refused && mixed.Writes == 0
            && Sample.Classify(new SparseStream(0x40000)) == LibcefPatchState.Unsupported);

        // Chunked scan boundary check (avoids loading entire libcef.dll into memory).
        var window = Sample.Sites[0].Window(false);
        bool acrossChunks = true;
        for (int offset = LibcefPatch.ChunkSize - window.Length - 2; offset <= LibcefPatch.ChunkSize + 1; offset++)
        {
            var file = new SparseStream(LibcefPatch.ChunkSize + 0x40000L);
            for (int i = 1; i < Sample.Sites.Count; i++) { file.Position = 0x10000L * i; file.Write(Sample.Sites[i].Window(false)); }
            file.Position = offset; file.Write(window);
            acrossChunks &= Sample.Classify(file) == LibcefPatchState.Original;
            Sample.Write(file, true);
            acrossChunks &= Sample.Classify(file) == LibcefPatchState.Patched
                && file.ReadAt(offset + Sample.Sites[0].Prefix.Length, 4).SequenceEqual(Sample.Sites[0].Patched);
            file.Position = LibcefPatch.ChunkSize + 0x20000L; file.Write(Sample.Sites[0].Window(true));
            acrossChunks &= Sample.Classify(file) == LibcefPatchState.Unsupported;
        }
        check("LibcefPatch handles windows crossing chunk boundaries and rejects duplicate matches", acrossChunks);
    }

    private static void Profile(Action<string, bool> check, string name, LibcefPatch patch, int port)
    {
        var library = Library(patch, false);
        bool orig = patch.Port == port && patch.Classify(library) == LibcefPatchState.Original;
        patch.Write(library, true);
        bool patched = patch.Classify(library) == LibcefPatchState.Patched && library.Writes == patch.Sites.Count && library.Equivalent(Library(patch, true));
        patch.Write(library, false);
        check($"{name} LibcefPatch profile binds port {port} and round-trips all sites cleanly",
            orig && patched && patch.Classify(library) == LibcefPatchState.Original && library.Equivalent(Library(patch, false)));
    }

    private static async Task LyricsLookup(Action<string, bool> check)
    {
        const string Hash = "d62a437719aba2b0da0a5d2ad5e14e51";
        const string Other = "0123456789abcdef0123456789abcdef";
        string lyric = Convert.ToBase64String(Encoding.UTF8.GetBytes("[id:$00000000]\n[00:01.47]我们之间的回忆\n[00:03.60]全部都小心地收集"));
        var requested = new List<Uri>();
        HttpResponseMessage Reply(Uri uri)
        {
            lock (requested) requested.Add(uri);
            string body = uri.Host switch
            {
                "mobiles.kugou.com" => "{\"status\":1,\"data\":{\"info\":[{\"hash\":\"" + Other + "\",\"songname\":\"同名歌\",\"singername\":\"别人\",\"duration\":181},"
                    + "{\"hash\":\"" + Hash.ToUpperInvariant() + "\",\"songname\":\"把回忆拼好给你\",\"singername\":\"张妙格\",\"duration\":181}]}}",
                "krcs.kugou.com" => "{\"status\":200,\"candidates\":[{\"id\":\"1\",\"accesskey\":\"0123456789ABCDEF0123456789ABCDEF\",\"song\":\"同名歌\",\"singer\":\"别人\",\"duration\":181000},"
                    + "{\"id\":\"511461352\",\"accesskey\":\"68AE8550EA30C9BDA452384B1C5B8E0C\",\"song\":\"把回忆拼好给你\",\"singer\":\"张妙格\",\"duration\":181000}]}",
                "lyrics.kugou.com" => uri.Query.Contains("id=511461352") ? "{\"status\":200,\"content\":\"" + lyric + "\"}" : "{\"status\":200,\"content\":\"\"}",
                _ => "{}"
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
        var song = new MediaTrack { Title = "把回忆拼好给你", Artist = "张妙格", End = TimeSpan.FromSeconds(181), Source = "酷狗音乐", SongId = "kugou:" + Hash };
        bool byHash, bySearch;
        using (var http = new HttpClient(new Handler(Reply))) using (var service = new LyricsService(http))
        {
            var lyrics = await service.FindAsync(song, true, default);
            var asked = KugouRequests();
            byHash = lyrics.Source == "酷狗音乐" && lyrics.At(2).Current == "我们之间的回忆"
                && asked[0].Host == "krcs.kugou.com" && asked[0].Query.Contains("hash=" + Hash) && asked[0].Query.Contains("duration=181000")
                && asked.All(u => u.Scheme == "https") && asked.All(u => u.Host != "mobiles.kugou.com");
        }
        // The other providers are asked at the same time (LyricsService.FindAll); only KuGou's requests are looked at.
        List<Uri> KugouRequests() { lock (requested) return [.. requested.Where(u => u.Host.EndsWith(".kugou.com", StringComparison.Ordinal))]; }
        requested.Clear();
        using (var http = new HttpClient(new Handler(Reply))) using (var service = new LyricsService(http))
        {
            var lyrics = await service.FindAsync(song with { Source = "Spotify", SongId = "" }, true, default);
            var asked = KugouRequests();
            bySearch = lyrics.Source == "酷狗音乐" && asked[0].Host == "mobiles.kugou.com"
                && asked[0].Query.Contains("keyword=" + Uri.EscapeDataString("把回忆拼好给你 张妙格"))
                && asked.Where(u => u.Host == "krcs.kugou.com").All(u => u.Query.Contains("hash=" + Hash))
                && lyrics.At(2).Current == "我们之间的回忆";
        }
        check("KuGou lyrics resolve by hash for KuGou tracks, by search for other players, and IsKugou detects source/id",
            byHash && bySearch && new MediaTrack { Source = "酷狗音乐" }.IsKugou && new MediaTrack { SongId = "kugou:" + new string('a', 32) }.IsKugou
            && MediaAppTarget.Plays(new MediaAppOwner(null, MediaAppTarget.ProcessName("kugou"), "kugou"), new MediaAppProcess(1, "KuGou", null, "kugou")));
    }

    private static async Task OfflineLookup(Action<string, bool> check)
    {
        var song = new MediaTrack { Title = "Offline song", Artist = "Nobody", Source = "Spotify", End = TimeSpan.FromMinutes(3) };
        async Task<Lyrics> Find(Func<Uri, HttpResponseMessage> reply)
        {
            using var http = new HttpClient(new Handler(reply));
            using var service = new LyricsService(http);
            return await service.FindAsync(song, true, default);
        }
        var unreachable = await Find(_ => throw new HttpRequestException("No such host is known.", null, null));
        var missing = await Find(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var partly = await Find(uri => uri.Host == "lrclib.net" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }
            : throw new HttpRequestException("No such host is known.", null, null));
        check("Lyrics marks Offline only when every provider is unreachable, not on 404 or partial reachability",
            unreachable is { Offline: true, Lines.Count: 0 } && missing is { Offline: false, Lines.Count: 0 } && partly is { Offline: false, Lines.Count: 0 });
    }

    private sealed class Handler(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply(request.RequestUri!));
    }

    private sealed class SparseStream(long length) : Stream
    {
        private readonly Dictionary<long, byte> _bytes = [];
        public int Writes;
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = (int)Math.Max(0, Math.Min(count, length - Position));
            for (int i = 0; i < read; i++) buffer[offset + i] = _bytes.GetValueOrDefault(Position + i);
            Position += read; return read;
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) _bytes[Position + i] = buffer[offset + i];
            Position += count; Writes++;
        }
        public byte[] ReadAt(long offset, int count) { Position = offset; var bytes = new byte[count]; ReadExactly(bytes); return bytes; }
        public bool Equivalent(SparseStream other) => _bytes.Keys.Union(other._bytes.Keys).All(k => _bytes.GetValueOrDefault(k) == other._bytes.GetValueOrDefault(k));
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => length + offset };
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
    }
}
