using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class AppleMusicLyricsTests
{
    private const string Ttml = "<tt xmlns='http://www.w3.org/ns/ttml'><body dur='4:37.500'><div><p begin='1.500' end='3.000'><span>前</span><span>一句</span></p><p begin='00:08.000' end='10s'>下一句</p></div></body></tt>";
    private static readonly MediaTrack Track = new() { Source = "Apple Music", Title = "唱月", Artist = "李耀陽", Album = "唱月 - Single", End = TimeSpan.FromSeconds(277.5) };

    public static async Task Run(string root, Action<string, bool> check)
    {
        var parsed = LyricsService.ParseAppleTtml(Ttml);
        var shortGap = LyricsService.ParseAppleTtml("<tt xmlns='http://www.w3.org/ns/ttml'><body><div><p begin='1' end='3'>前一句</p><p begin='5' end='7'>下一句</p></div></body></tt>");
        check("Apple TTML parses line timing, word spans, long instrumental gaps, and keeps lines across short gaps",
            parsed.Synced && parsed.At(2).Current == "前一句" && parsed.At(4).Current == "♪" && parsed.At(9).Current == "下一句"
            && shortGap.At(4).Current == "前一句" && shortGap.At(6).Current == "下一句");

        check("The line after the one on show is told with the seconds until it starts, and none after the last",
            shortGap.Following(2) is { Text: "下一句", In: 3 } && shortGap.Following(0) is { Text: "前一句", In: 1 } && shortGap.Following(1000) is null
            && parsed.Following(2) is { Text: "♪" } pause && pause.In > 0 && pause.In <= 1);

        var reported = Track with { PositionKnown = true, ReportedPosition = TimeSpan.FromSeconds(1.35) };
        check("Apple Music lines lead by 0.2s for Apple Music only",
            parsed.At(reported, DateTimeOffset.UtcNow).Current == "前一句"
            && parsed.At(reported with { Source = "网易云音乐" }, DateTimeOffset.UtcNow).Current == "♪");

        var plain = LyricsService.ParseAppleTtml("<tt xmlns='http://www.w3.org/ns/ttml'><body><div><p>第一行</p><p>第二行</p></div></body></tt>");
        bool rejected = false;
        try { LyricsService.ParseAppleTtml("<!DOCTYPE tt [<!ENTITY x SYSTEM 'file:///missing'>]><tt>&x;</tt>"); }
        catch (System.Xml.XmlException) { rejected = true; }
        check("Apple TTML keeps untimed lyrics as plain text and rejects XML external entities", !plain.Synced && plain.Lines.Count == 2 && rejected);

        // Apple Music's cache folders are hidden system folders.
        string folder = Path.Combine(root, "apple-cache"), hidden = Path.Combine(folder, "15ZD3MVJ"); Directory.CreateDirectory(hidden);
        File.SetAttributes(hidden, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
        var now = DateTime.UtcNow;
        string Write(string name, string ttml, DateTime written)
        {
            string path = Path.Combine(hidden, name);
            File.WriteAllText(path, JsonSerializer.Serialize(new { lyricsId = "AP_1632686041", status = "success", ttml }));
            File.SetCreationTimeUtc(path, written); File.SetLastWriteTimeUtc(path, written);
            return path;
        }
        string Other(string text, string length) => $"<tt xmlns='http://www.w3.org/ns/ttml'><body dur='{length}'><div><p begin='1.000'>{text}</p></div></body></tt>";
        string file = Write("ttmlLyrics[1].json", Ttml, now);
        Write("ttmlLyrics[2].json", Other("另一首同时写入", "3:25.333"), now);
        Write("ttmlLyrics[3].json", Other("十分钟前的同长歌曲", "4:37.400"), now.AddMinutes(-10));
        Write("ttmlLyrics[4].json", Other("下一首", "4:38.000"), now.AddSeconds(8));
        Write("ttmlLyrics[5].json", Other("稍早写入的同长歌曲", "4:37.500"), now.AddSeconds(-12));

        using (var web = new Web())
        using (var service = new LyricsService(web.Http, () => [folder]))
        {
            var result = await service.FindAsync(Track, true, default);
            check("Apple Music matches hidden-folder cache by write time and length without querying apple.com",
                result.Source == "Apple Music" && result.At(2).Current == "前一句" && web.Urls.All(u => !u.Host.EndsWith("apple.com")));
        }

        // Halfway through the song its file was written about 120 seconds ago.
        var playing = Track with { ReportedPosition = TimeSpan.FromSeconds(120), PositionAt = DateTimeOffset.UtcNow };
        string midway = Path.Combine(root, "apple-midway"); Directory.CreateDirectory(midway);
        File.Copy(file, Path.Combine(midway, "ttmlLyrics[1].json"));
        File.SetCreationTimeUtc(Path.Combine(midway, "ttmlLyrics[1].json"), now.AddSeconds(-120)); File.SetLastWriteTimeUtc(Path.Combine(midway, "ttmlLyrics[1].json"), now.AddSeconds(-120));
        bool midwayMatched, oldRejected, lengthRejected;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [midway]))
            midwayMatched = (await service.FindAsync(playing, true, default)).Source == "Apple Music";
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [midway]))
            oldRejected = (await service.FindAsync(Track, true, default)).Lines.Count == 0;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [folder]))
            lengthRejected = (await service.FindAsync(Track with { End = TimeSpan.FromSeconds(240) }, true, default)).Lines.Count == 0;
        check("Apple cache matches midway start time and rejects stale or mismatched-length files",
            midwayMatched && oldRejected && lengthRejected);

        // Untimed lyrics carry no length.
        const string Untimed = "<tt xmlns='http://www.w3.org/ns/ttml'><body><div><p>我寻过山</p><p>诗中桃花</p></div></body></tt>";
        bool untimedOk = true;
        foreach (var (name, written, used) in new[] { ("apple-untimed", now.AddSeconds(2), true), ("apple-untimed-earlier", now.AddSeconds(-6), false) })
        {
            string untimed = Path.Combine(root, name); Directory.CreateDirectory(untimed);
            string path = Path.Combine(untimed, "ttmlLyrics[1].json");
            File.WriteAllText(path, JsonSerializer.Serialize(new { lyricsId = "CP_1681962363", status = "success", ttml = Untimed }));
            File.SetCreationTimeUtc(path, written); File.SetLastWriteTimeUtc(path, written);
            using var web = new Web(); using var service = new LyricsService(web.Http, () => [untimed]);
            var result = await service.FindAsync(Track, true, default);
            untimedOk &= used ? result is { Source: "Apple Music", Synced: false, Lines.Count: 2 } : result.Lines.Count == 0;
        }
        check("Untimed Apple cache files are used only when written as the song started", untimedOk);

        string Lrc(bool synced) => JsonSerializer.Serialize(new { trackName = Track.Title, artistName = "李耀阳", duration = 277.5,
            syncedLyrics = synced ? "[00:01]LRCLIB同步" : "", plainLyrics = "LRCLIB纯文本" });
        string QqSearch = JsonSerializer.Serialize(new { code = 0, data = new { song = new { list = new[] { new {
            songmid = "000000000000AA", songname = Track.Title, singer = new[] { new { name = "李耀阳" } }, albumname = "唱月", interval = 278 } } } } });
        string QqRpc = JsonSerializer.Serialize(new { code = 0, lyric = new { code = 0, data = new { lyric = Convert.ToBase64String(Encoding.UTF8.GetBytes("[00:01]QQ同步")) } } });
        bool fallbackOrder = true;
        foreach (bool qqWorks in new[] { true, false })
        {
            using var web = new Web { Others = u => u.Host switch {
                "lrclib.net" => Lrc(false),
                "c.y.qq.com" => qqWorks ? QqSearch : "{}",
                "u.y.qq.com" => QqRpc,
                "music.163.com" when u.AbsolutePath.Contains("search") => JsonSerializer.Serialize(new { result = new { songs = new[] { new { id = 1, name = Track.Title, artists = new[] { new { name = "李耀阳" } }, duration = 277500 } } } }),
                "music.163.com" => JsonSerializer.Serialize(new { lrc = new { lyric = "[00:01]网易同步" } }),
                _ => "{}" } };
            using var service = new LyricsService(web.Http, () => []);
            var result = await service.FindAsync(Track, true, default);
            fallbackOrder &= result.Source == (qqWorks ? "QQ 音乐" : "网易云音乐") && result.Synced;
        }
        using (var web = new Web { Others = u => u.Host == "lrclib.net" ? Lrc(true) : "{}" })
        using (var service = new LyricsService(web.Http, () => []))
            fallbackOrder &= (await service.FindAsync(Track, true, default)) is { Synced: true, Source: "LRCLIB" };
        check("Apple Music falls back across QQ, NetEase, and LRCLIB for synced lyrics", fallbackOrder);

        bool plainFallback, nonAppleIsolated;
        using (var web = new Web { Others = u => u.Host == "lrclib.net" ? Lrc(false) : "{}" })
        using (var service = new LyricsService(web.Http, () => []))
            plainFallback = (await service.FindAsync(Track, true, default)) is { Synced: false, Lines.Count: > 0 };
        using (var web = new Web())
        using (var service = new LyricsService(web.Http, () => throw new InvalidOperationException("Non-Apple source touched Apple cache")))
        {
            await service.FindAsync(Track with { Source = "Google Chrome" }, true, default);
            nonAppleIsolated = web.Urls.All(u => !u.Host.EndsWith("apple.com"));
        }
        check("Apple keeps plain LRCLIB fallback when synced providers fail, and non-Apple tracks ignore Apple cache", plainFallback && nonAppleIsolated);

        // Remembered lyric ID persistence, corruption recovery, and regression guards against cross-song misuse.
        string remembered = Path.Combine(root, "apple-remembered"), saved = Path.Combine(root, "apple-music-lyrics.json"); Directory.CreateDirectory(remembered);
        string firstPlay = Path.Combine(remembered, "ttmlLyrics[1].json");
        File.Copy(file, firstPlay); File.SetCreationTimeUtc(firstPlay, now); File.SetLastWriteTimeUtc(firstPlay, now);
        bool firstMatched, restartedMatched, noIdIgnored, damagedIgnored;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], saved))
            firstMatched = (await service.FindAsync(Track, true, default)).Source == "Apple Music" && File.Exists(saved);
        File.SetCreationTimeUtc(firstPlay, now.AddMinutes(-30)); File.SetLastWriteTimeUtc(firstPlay, now.AddMinutes(-30));
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], saved))
            restartedMatched = (await service.FindAsync(Track, true, default)).Source == "Apple Music";
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], Path.Combine(root, "apple-music-lyrics-none.json")))
            noIdIgnored = (await service.FindAsync(Track, true, default)).Lines.Count == 0;
        File.WriteAllText(Path.Combine(root, "apple-music-lyrics-damaged.json"), "{");
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], Path.Combine(root, "apple-music-lyrics-damaged.json")))
            damagedIgnored = (await service.FindAsync(Track, true, default)).Lines.Count == 0;
        check("Apple lyric ID map persists matches across restarts and safely ignores missing or damaged stores",
            firstMatched && restartedMatched && noIdIgnored && damagedIgnored);

        // Midway after a pause or written minutes late still matches unique same-length cache.
        var midwayTrack = Track with { ReportedPosition = TimeSpan.FromSeconds(60), PositionAt = DateTimeOffset.UtcNow };
        string late2 = Path.Combine(root, "apple-written-late"); Directory.CreateDirectory(late2);
        string lateFile = Path.Combine(late2, "ttmlLyrics[1].json");
        File.Copy(file, lateFile); File.SetCreationTimeUtc(lateFile, now.AddMinutes(3)); File.SetLastWriteTimeUtc(lateFile, now.AddMinutes(3));
        bool midwayPauseOk, writtenLateOk;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered]))
            midwayPauseOk = (await service.FindAsync(midwayTrack, true, default)).Source == "Apple Music";
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [late2]))
            writtenLateOk = (await service.FindAsync(Track, true, default)).Source == "Apple Music";
        check("Unique same-length Apple cache matches midway after a pause or when written minutes late", midwayPauseOk && writtenLateOk);

        // Regression guards: do not misuse another song's cached lyrics by duration alone.
        string twoEarlier = Path.Combine(root, "apple-two-earlier"); Directory.CreateDirectory(twoEarlier);
        string ownSong = Path.Combine(twoEarlier, "ttmlLyrics[1].json"), otherSong = Path.Combine(twoEarlier, "ttmlLyrics[2].json");
        File.Copy(firstPlay, ownSong); File.SetCreationTimeUtc(ownSong, now.AddMinutes(-30)); File.SetLastWriteTimeUtc(ownSong, now.AddMinutes(-30));
        File.WriteAllText(otherSong, JsonSerializer.Serialize(new { lyricsId = "AP_1524793900", status = "success", ttml = Other("同长的另一首歌", "4:37.500") }));
        File.SetCreationTimeUtc(otherSong, now.AddMinutes(-5)); File.SetLastWriteTimeUtc(otherSong, now.AddMinutes(-5));
        string claimed = Path.Combine(root, "apple-music-lyrics-claimed.json");
        File.WriteAllText(claimed, JsonSerializer.Serialize(new Dictionary<string, string> { ["exile\nTaylor Swift\nfolklore\n278"] = "AP_1632686041" }));
        bool seenFromStartRejected, twoDiffRejected, claimedRejected;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered]))
            seenFromStartRejected = (await service.FindAsync(Track with { State = MediaState.Playing, PositionAt = DateTimeOffset.UtcNow.AddSeconds(-60) }, true, default)).Lines.Count == 0;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [twoEarlier]))
            twoDiffRejected = (await service.FindAsync(midwayTrack, true, default)).Lines.Count == 0;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], claimed))
            claimedRejected = (await service.FindAsync(midwayTrack, true, default)).Lines.Count == 0;
        check("Apple cache rejects old files when seen from start, ambiguous by length, or claimed by another title",
            seenFromStartRejected && twoDiffRejected && claimedRejected);

        // Upgrade migration: shared lyric ID mapped to multiple titles is dropped while single-song mappings survive.
        string shared = Path.Combine(root, "apple-music-lyrics-shared.json");
        File.WriteAllText(shared, JsonSerializer.Serialize(new Dictionary<string, string> { [Track.SongKey] = "AP_1632686041", ["exile\nTaylor Swift\nfolklore\n278"] = "AP_1632686041" }));
        bool sharedDropped, singleKept;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], shared))
            sharedDropped = (await service.FindAsync(Track, true, default)).Lines.Count == 0;
        using (var web = new Web()) using (var service = new LyricsService(web.Http, () => [remembered], saved))
            singleKept = (await service.FindAsync(Track, true, default)).Source == "Apple Music";
        check("Apple lyric ID store drops ambiguous multi-title mappings on load while retaining unique ones", sharedDropped && singleKept);

        // File watcher reports new cache files inside hidden folders.
        string watched = Path.Combine(root, "apple-watched"), watchedHidden = Path.Combine(watched, "SAXCYR7O"); Directory.CreateDirectory(watchedHidden);
        File.SetAttributes(watchedHidden, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
        using (var web = new Web())
        using (var service = new LyricsService(web.Http, () => [watched]))
        {
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.AppleLyricsWritten += () => written.TrySetResult();
            await service.FindAsync(Track, true, default);
            File.Copy(file, Path.Combine(watchedHidden, "ttmlLyrics[1].json"));
            check("Apple cache watcher reports newly written lyric files inside hidden folders", await Task.WhenAny(written.Task, Task.Delay(5000)) == written.Task);
        }

        // Third-party fallback is replaced once Apple Music caches lyrics; cancelled lookup throws.
        string late = Path.Combine(root, "apple-late"); Directory.CreateDirectory(late);
        using (var web = new Web { Others = u => u.Host == "lrclib.net" ? Lrc(true) : "{}" })
        using (var service = new LyricsService(web.Http, () => [late]))
        {
            bool thirdPartyFirst = (await service.FindAsync(Track, true, default)).Source == "LRCLIB";
            File.Copy(file, Path.Combine(late, "ttmlLyrics.json"));
            File.SetCreationTimeUtc(Path.Combine(late, "ttmlLyrics.json"), DateTime.UtcNow); File.SetLastWriteTimeUtc(Path.Combine(late, "ttmlLyrics.json"), DateTime.UtcNow);
            bool appleReplaces = (await service.FindAsync(Track, true, default)).Source == "Apple Music";
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            bool cancelled = false;
            try { await service.FindAsync(Track, true, cancel.Token); } catch (OperationCanceledException) { cancelled = true; }
            check("Late Apple cache replaces third-party fallback and cancelled lookups throw cleanly", thirdPartyFirst && appleReplaces && cancelled);
        }
    }

    private sealed class Web : HttpMessageHandler
    {
        public Func<Uri, string> Others { get; init; } = _ => "{}";
        public List<Uri> Urls { get; } = [];
        public HttpClient Http { get; }
        public Web() => Http = new HttpClient(this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Others(request.RequestUri!)) });
        }
    }
}
