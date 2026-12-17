using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class QqLyricsTests
{
    private const string Mid = "000000000000AA";
    private const string Lrc = "[00:02.00]前一句\n[00:08.00]当前 &amp; 歌词\n[00:15.00]后一句\n[02:15.75]最后一句";
    // The lines a clip that starts 40 s into the song passes: the timings are the whole song's, so a position inside the clip
    // lands on one of its own lines.
    private const string ClipLrc = "[00:40.00]片段第一句\n[00:48.00]片段第二句\n[00:56.00]片段第三句\n[00:62.00]片段第四句";
    private static string Rpc(string text = Lrc) => JsonSerializer.Serialize(new { code = 0, lyric = new { code = 0, data = new { lyric = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) } } });
    private static object Song(string mid = Mid, string title = "Song", string artist = "Guest", string album = "Album", int duration = 140)
        => new { songmid = mid, songname = title, singer = new[] { new { name = "Artist" }, new { name = artist } }, albumname = album, interval = duration };
    private static string Search(params object[] songs) => JsonSerializer.Serialize(new { code = 0, data = new { song = new { list = songs } } });
    private static string PreviewRpc(string mid = Mid, string text = Lrc) => JsonSerializer.Serialize(new
    {
        code = 0,
        lyric = new { code = 0, data = new { lyric = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) } },
        info = new { code = 0, data = new { track_info = new { mid, id = 1, interval = 140,
            file = new { b_30s = 15000, e_30s = 45000, try_begin = 40000, try_end = 100000 } } } }
    });

    public static async Task Run(Action<string, bool> check)
    {
        var track = new MediaTrack { Source = "QQ 音乐", Title = "Song", Artist = "Artist/Guest", Album = "Album", End = TimeSpan.FromSeconds(140) };
        using var handler = new Handler(request => request.RequestUri!.AbsolutePath.Contains("search_for_qq_cp")
            ? Search(Song("wrongTitle01", title: "Song (Live)"), Song("wrongSinger1", artist: "Someone Else"),
                Song("wrongAlbum01", album: "Live Album"), Song("wrongLength1", duration: 180), Song()) : Rpc());
        using var http = new HttpClient(handler); using var service = new LyricsService(http);
        bool waitsForDuration = (await service.FindAsync(track with { End = TimeSpan.Zero }, true, default)).Lines.Count == 0 && handler.Urls.Count == 0;
        var lyrics = await service.FindAsync(track with { EmbeddedLyrics = "[00:01]其他来源", CurrentLyric = "管道单句" }, true, default);
        check("QQ search waits for duration, selects matching recording via search_for_qq_cp, decodes entities, and sends safe headers",
            waitsForDuration && handler.Urls.Count == 2 && handler.Parameters.Single().GetProperty("songMID").GetString() == Mid
            && lyrics.Source == "QQ 音乐" && lyrics.Lines.Count == 4 && lyrics.At(10) == ("前一句", "当前 & 歌词", "后一句")
            && lyrics.Lines[^1].Seconds == 135.75 && handler.HeadersCorrect);
        await service.FindAsync(track with { CurrentLyric = "新管道单句", ReportedPosition = TimeSpan.FromSeconds(20) }, true, default);
        check("QQ line and position changes reuse the complete lyric cache", handler.Urls.Count == 2);

        // Ten seconds into a clip that starts 40 s into the song: the line sung is the one at 0:50, not the one at 0:10.
        var previewTrack = track with { End = TimeSpan.FromSeconds(60), State = MediaState.Paused,
            ReportedPosition = TimeSpan.FromSeconds(10), CurrentLyric = "后一句", CurrentLyricStart = TimeSpan.FromSeconds(14.96) };
        using (var preview = new Handler(request => request.RequestUri!.Host == "c.y.qq.com"
            ? Search(Song("shortWrong01", album: "", duration: 59), Song()) : PreviewRpc()))
        using (var client = new HttpClient(preview)) using (var lookup = new LyricsService(client))
        {
            var result = await lookup.FindAsync(previewTrack, true, default);
            check("QQ VIP preview matches the full recording, keeps full-song lyrics, and places the clip's position in the song",
                result.QqPreview && result.QqPreviewStart == 40 && result.Lines.Count == 4 && preview.Parameters.Single().GetProperty("songMID").GetString() == Mid
                && result.Lines[^1].Seconds == 135.75 && result.At(previewTrack, DateTimeOffset.UtcNow) == ("当前 & 歌词", "后一句", "最后一句"));
        }

        using (var clip = new Handler(request => request.RequestUri!.Host == "c.y.qq.com" ? Search(Song()) : PreviewRpc(text: ClipLrc)))
        using (var client = new HttpClient(clip)) using (var lookup = new LyricsService(client))
        {
            var playing = previewTrack with { ReportedPosition = TimeSpan.FromSeconds(1), CurrentLyric = "片段第一句", CurrentLyricStart = TimeSpan.FromSeconds(39.96) };
            var result = await lookup.FindAsync(playing, true, default);
            // The player still reports the line it was on while the bar already shows where a seek is going.
            var seeked = result.Around(playing, TimeSpan.FromSeconds(10), 1, 1);
            check("QQ preview reads a seek's target from the clip's start before the player reports its line",
                result.QqPreviewStart == 40 && seeked.Current == "片段第二句"
                && seeked.Before is ["片段第一句"] && seeked.After is ["片段第三句"]
                && result.At(playing, DateTimeOffset.UtcNow) == ("", "片段第一句", "片段第二句"));
            // The words are timed to the whole song as the lines are, so the clip's ninth second sweeps its own line.
            var (words, sweep) = result.Karaoke(playing with { State = MediaState.Playing }, TimeSpan.FromSeconds(9), null, true);
            check("QQ preview sweeps its words on the whole song's timing",
                words is [{ Count: 5 } first] && first.Time == 48 && sweep.Sung is > 0 and < 5 && sweep.Rate > 0);
            // The bar's pointer and the lyrics it looks at read one frame: a clip position finds its line through the same shift.
            check("QQ preview places a bar position on the clip's own line",
                result.IndexAt(playing, 10) == 1 && (result with { QqPreviewStart = null }).IndexAt(playing, 10) == -1);
        }

        bool previewRejected = true;
        foreach (string response in new[] { Rpc(), PreviewRpc(mid: "wrongSongId1") })
        {
            using var invalid = new Handler(request => request.RequestUri!.Host == "c.y.qq.com" ? Search(Song()) : response);
            using var client = new HttpClient(invalid); using var lookup = new LyricsService(client);
            previewRejected &= (await lookup.FindAsync(previewTrack, true, default)).Lines.Count == 0 && invalid.Urls.Count == 2;
        }
        foreach (var sample in new[] { (Track: previewTrack with { Album = "" }, Songs: Search(Song())),
            (Track: previewTrack, Songs: Search(Song(), Song("otherVersion1", duration: 180))) })
        {
            using var ambiguous = new Handler(_ => sample.Songs);
            using var client = new HttpClient(ambiguous); using var lookup = new LyricsService(client);
            previewRejected &= (await lookup.FindAsync(sample.Track, true, default)).Lines.Count == 0 && ambiguous.Urls.Count == 1;
        }
        check("QQ preview rejects missing/mismatched preview metadata and incomplete or ambiguous identities", previewRejected);

        bool directPreviewOk, legacyPreviewOk;
        using (var directPreview = new Handler(_ => PreviewRpc()))
        using (var client = new HttpClient(directPreview)) using (var lookup = new LyricsService(client))
            directPreviewOk = (await lookup.FindAsync(previewTrack with { SongId = "qqid:1" }, true, default)).QqPreview && directPreview.Urls.Count == 1;
        using (var legacyPreview = new Handler(request => request.RequestUri!.AbsolutePath.Contains("search_for_qq_cp") ? Search(Song()) :
            request.RequestUri.Host == "u.y.qq.com" ? PreviewRpc(text: "") : JsonSerializer.Serialize(new { code = 0, lyric = Lrc })))
        using (var client = new HttpClient(legacyPreview)) using (var lookup = new LyricsService(client))
            legacyPreviewOk = (await lookup.FindAsync(previewTrack, true, default)) is { QqPreview: true, Lines.Count: 4 } && legacyPreview.Urls.Count == 3;
        check("Direct QQ preview identity and legacy lyric fallback both preserve preview mode", directPreviewOk && legacyPreviewOk);

        var repeated = Lyrics.Parse("[00:08]第一段之前\n[00:15]重复句\n[00:22]第一段之后\n[01:38]第二段之前\n[01:45]重复句\n[01:52]第二段之后", null, 140, "QQ 音乐") with { QqPreview = true };
        var chorus = previewTrack with { CurrentLyric = "重复句", CurrentLyricStart = TimeSpan.FromSeconds(104.95) };
        check("QQ preview cue disambiguates repeated choruses, holds steady on pause, and follows backward seek",
            repeated.At(chorus, DateTimeOffset.UtcNow) == ("第二段之前", "重复句", "第二段之后")
            && repeated.At(chorus, DateTimeOffset.UtcNow.AddMinutes(5)) == ("第二段之前", "重复句", "第二段之后")
            && repeated.At(chorus with { CurrentLyricStart = TimeSpan.FromSeconds(15) }, DateTimeOffset.UtcNow) == ("第一段之前", "重复句", "第一段之后"));
        check("QQ preview without cue never guesses chorus, and gaps or disconnects clear neighbors",
            repeated.At(chorus with { CurrentLyricStart = null }, DateTimeOffset.UtcNow) == ("", "重复句", "")
            && repeated.At(chorus with { CurrentLyric = "", CurrentLyricStart = null }, DateTimeOffset.UtcNow) == ("", "♪", "")
            && repeated.At(chorus with { CurrentLyric = null, CurrentLyricStart = null }, DateTimeOffset.UtcNow) == ("", "", ""));

        bool directIdsOk = true;
        foreach (string identity in new[] { "qq:" + Mid, "qqid:1" })
        {
            using var direct = new Handler(_ => Rpc()); using var client = new HttpClient(direct); using var lookup = new LyricsService(client);
            var result = await lookup.FindAsync(track with { Source = "后台播放器", SongId = identity }, true, default);
            directIdsOk &= result.Lines.Count == 4 && direct.Urls.Count == 1 && direct.Urls[0].Host == "u.y.qq.com" &&
                (identity.StartsWith("qqid:") ? direct.Parameters[0].GetProperty("songID").GetInt64() == 1 : direct.Parameters[0].GetProperty("songMID").GetString() == Mid);
        }
        check("Known QQ songMID and songID identities bypass search", directIdsOk);

        bool legacyFallbackOk = true;
        foreach (string response in new[] { "{\"code\":0,\"lyric\":{\"code\":0,\"data\":{\"lyric\":\"not-base64\"}}}", "{\"code\":1000,\"lyric\":{\"code\":0}}" })
        {
            using var legacy = new Handler(request => request.RequestUri!.Host == "u.y.qq.com" ? response : JsonSerializer.Serialize(new { code = 0, lyric = Lrc }));
            using var client = new HttpClient(legacy); using var lookup = new LyricsService(client);
            var result = await lookup.FindAsync(track with { SongId = "qq:" + Mid }, true, default);
            legacyFallbackOk &= result.At(10).Next == "后一句" && legacy.Urls.Count == 2 && legacy.Urls[1].AbsolutePath.Contains("fcg_query_lyric_new");
        }
        check("Invalid QQ RPC payloads fall back to QQ's legacy lyric endpoint", legacyFallbackOk);

        bool noMatchFallback, offlineFallback;
        using (var none = new Handler(_ => "{\"code\":0,\"data\":{\"song\":{\"list\":[]}}}"))
        using (var client = new HttpClient(none)) using (var lookup = new LyricsService(client))
            noMatchFallback = (await lookup.FindAsync(track, true, default)).Lines.Count == 0 && none.Urls.Count == 1 && none.Urls[0].Host == "c.y.qq.com" && AskedOthers(none);
        using (var offline = new Handler(_ => "{}", HttpStatusCode.ServiceUnavailable))
        using (var client = new HttpClient(offline)) using (var lookup = new LyricsService(client))
            offlineFallback = (await lookup.FindAsync(track with { SongId = "qq:" + Mid }, true, default)).Lines.Count == 0 && offline.Urls.Count == 4 && AskedOthers(offline);
        check("QQ misses and endpoint failures fall through to other providers without retrying QQ", noMatchFallback && offlineFallback);

        // c.y.qq.com's search answers 500 (as on 2026-12-05); the same search at shc.y.qq.com answers.
        using (var hosts = new HostHandler(uri => uri.Host switch
        {
            "c.y.qq.com" => (HttpStatusCode.InternalServerError, "{}"),
            "shc.y.qq.com" => (HttpStatusCode.OK, Search(Song())),
            "u.y.qq.com" => (HttpStatusCode.OK, Rpc()),
            _ => (HttpStatusCode.NotFound, ""),
        }))
        using (var client = new HttpClient(hosts)) using (var lookup = new LyricsService(client))
        {
            var result = await lookup.FindAsync(track, true, default);
            check("QQ's search is asked at both its addresses at once, and the one that answers is used",
                result.Source == "QQ 音乐" && result.Lines.Count == 4
                && hosts.Seen.Any(u => u.Host == "c.y.qq.com" && u.AbsolutePath.EndsWith("search_for_qq_cp"))
                && hosts.Seen.Any(u => u.Host == "shc.y.qq.com" && u.AbsolutePath.EndsWith("search_for_qq_cp"))
                && hosts.Referrers.All(r => r == "https://y.qq.com/"));
        }

        using (var empty = new Handler(_ => "{\"code\":0,\"lyric\":{\"code\":0,\"data\":{\"lyric\":\"\"}}}"))
        using (var client = new HttpClient(empty)) using (var lookup = new LyricsService(client))
        {
            await lookup.FindAsync(track with { SongId = "qq:" + Mid }, true, default);
            int first = empty.Urls.Count;
            await lookup.FindAsync(track with { SongId = "qq:" + Mid }, true, default);
            int before = empty.Urls.Count;
            var invalid = await lookup.FindAsync(track with { SongId = "qq:bad&mid" }, true, default);
            check("Empty QQ results do not poison cache, and invalid QQ mids skip QQ and query other providers",
                first == 2 && before == first * 2 && invalid.Lines.Count == 0 && empty.Urls.Count == before && AskedOthers(empty));
        }
    }

    private static bool AskedOthers(Handler handler) => new[] { "mobiles.kugou.com", "music.163.com", "lrclib.net" }.All(host => handler.Others.Any(u => u.Host == host));

    private sealed class HostHandler(Func<Uri, (HttpStatusCode Status, string Body)> reply) : HttpMessageHandler
    {
        private readonly List<Uri> _seen = [];
        private readonly List<string> _referrers = [];
        public Uri[] Seen { get { lock (_seen) return [.. _seen]; } }
        // The Referer each QQ request was sent with.
        public string[] Referrers { get { lock (_seen) return [.. _referrers]; } }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (_seen) { _seen.Add(uri); if (uri.Host.EndsWith(".y.qq.com")) _referrers.Add(request.Headers.Referrer?.AbsoluteUri ?? ""); }
            var (status, body) = reply(uri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, string> response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<Uri> Urls { get; } = [];
        public List<Uri> Others { get; } = [];
        public List<JsonElement> Parameters { get; } = [];
        public bool HeadersCorrect { get; private set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            if (uri.Host is not ("u.y.qq.com" or "c.y.qq.com")) { Others.Add(uri); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); }
            Urls.Add(uri);
            HeadersCorrect &= request.Headers.Referrer?.AbsoluteUri == "https://y.qq.com/" && request.Headers.UserAgent.ToString().Contains("BrimDeck") && request.Headers.Authorization is null && !request.Headers.Contains("Cookie");
            if (uri.Host == "u.y.qq.com")
            {
                using var json = JsonDocument.Parse(Uri.UnescapeDataString(uri.Query[6..]));
                Parameters.Add(json.RootElement.GetProperty("lyric").GetProperty("param").Clone());
            }
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(response(request), Encoding.UTF8, "application/json") });
        }
    }
}
