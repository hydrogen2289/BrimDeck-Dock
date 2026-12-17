using System.Net;
using BrimDeck.Core;

internal static class MusicTests
{
    public static async Task Run(Action<string, bool> check)
    {
        await MediaRoutingTests.Run(check);
        SeekPreview(check);
        MediaPlaybackStackTests.Run(check);
        HorizontalSwipeTests.Run(check);

        var modes = new MediaTrack { CanRepeat = true, CanShuffle = true, Repeat = MediaRepeat.List };
        check("Modes cycle list, single, shuffle, order, list", MusicPlaybackModes.Next(modes) == MusicPlaybackMode.Track
            && MusicPlaybackModes.Next(modes with { Repeat = MediaRepeat.Track }) == MusicPlaybackMode.Shuffle
            && MusicPlaybackModes.Next(modes with { Shuffle = true }) == MusicPlaybackMode.Order
            && MusicPlaybackModes.Next(modes with { Repeat = MediaRepeat.None }) == MusicPlaybackMode.List);
        check("Supported modes omit shuffle when unsupported and hide control when none supported",
            MusicPlaybackModes.Supported(modes with { CanShuffle = false }).SequenceEqual([MusicPlaybackMode.List, MusicPlaybackMode.Track, MusicPlaybackMode.Order])
            && MusicPlaybackModes.Supported(new MediaTrack()).Count == 0);

        PageLayout(check);
        CompactLayout(check);
        MarqueeAndTitle(check);
        WashField(check);

        var now = DateTimeOffset.UtcNow;
        const string credit = "{\"t\":1000,\"c\":[{\"tx\":\"作曲: \"},{\"tx\":\"测试作者\",\"li\":\"https://example.com/avatar\"}]}";
        check("JSON lyric credits retain text and timing in LRC", Lyrics.Parse(credit + "\n[00:03]正文", null, 10, "test").At(1).Current == "作曲: 测试作者");
        var creditYrc = Lyrics.ParseYrc(credit + "\n{invalid}\n[3000,1000](3000,1000,0)正文", 10, "test");
        var badCreditTime = Lyrics.ParseYrc("{\"t\":\"bad\",\"c\":[{\"tx\":\"甲\"}]}\n{\"t\":null,\"c\":[{\"tx\":\"乙\"}]}\n[3000,1000](3000,1000,0)正文", 10, "test");
        check("YRC credits have no invented word times and malformed or non-numeric metadata is skipped",
            creditYrc.Lines.Count == 2 && creditYrc.Lines[0].Text == "作曲: 测试作者" && creditYrc.Lines[0].Words is null && creditYrc.Lines[1].Words is { Count: 1 }
            && badCreditTime.Lines.Count == 1 && badCreditTime.Lines[0].Text == "正文");

        var simulated = Lyrics.Parse("[00:00]一二三四\n[00:04]下一行", null, 10, "test");
        var simulationTrack = new MediaTrack { End = TimeSpan.FromSeconds(10), ReportedPosition = TimeSpan.FromSeconds(2), PositionAt = now, State = MediaState.Playing };
        var nativeTiming = Lyrics.ParseYrc("[0,4000](0,1000,0)一(1000,3000,0)二", 10, "test");
        check("Simulated karaoke defaults off and native word timing always wins over simulation",
            !new DeckSettings().MusicSimulatedKaraoke && simulated.Karaoke(simulationTrack, now).Words is null
            && nativeTiming.Karaoke(simulationTrack, now, simulate: true) == nativeTiming.Karaoke(simulationTrack, now));
        var simulation = simulated.Karaoke(simulationTrack, now, simulate: true);
        check("Simulated karaoke sweeps half the line at midpoint and pauses with playback",
            simulation.Words is not null && Math.Abs(simulation.Sweep.Sung - 2) < 0.001
            && simulated.Karaoke(simulationTrack with { State = MediaState.Paused }, now, simulate: true).Sweep.Rate == 0);
        // Three lines sung at a character a second, then an interlude of 18 seconds before the last line.
        var interlude = Lyrics.Parse("[00:00]一二三四\n[00:04]五六七八\n[00:08]甲乙丙丁\n[00:30]下一句", null, 40, "test");
        MediaTrack PlayingAt(double seconds) => new() { End = TimeSpan.FromSeconds(40), ReportedPosition = TimeSpan.FromSeconds(seconds), PositionAt = now, State = MediaState.Playing };
        check("Simulated karaoke follows song pace and rests on the last character through an interlude",
            Math.Abs(interlude.CharacterSeconds() - 1) < .001
            && interlude.Karaoke(PlayingAt(10), now, simulate: true).Sweep is { Rate: 1 } middle && Math.Abs(middle.Sung - 2) < .001
            && interlude.Karaoke(PlayingAt(13), now, simulate: true) is { Words: not null, Sweep: { Sung: 4, Rate: 0 } }
            && interlude.Karaoke(PlayingAt(29.9), now, simulate: true).Sweep is { Sung: 4, Rate: 0 }
            && interlude.Karaoke(PlayingAt(30.5), now, simulate: true).Sweep.Sung is > 0 and < 3);
        var lastLine = Lyrics.Parse("[00:00]一二\n[00:02]三四", null, 60, "test");
        check("Simulated karaoke sweeps the last line at the song's pace, not until the song ends",
            lastLine.Karaoke(PlayingAt(3), now, simulate: true).Sweep is { Rate: 1 } && lastLine.Karaoke(PlayingAt(10), now, simulate: true).Sweep is { Sung: 2, Rate: 0 });

        var track = new MediaTrack { Title = "测试曲目", Artist = "测试歌手", Start = TimeSpan.FromSeconds(10), End = TimeSpan.FromSeconds(210), ReportedPosition = TimeSpan.FromSeconds(20), PositionAt = now, State = MediaState.Playing, Rate = 2 };
        check("Playback position applies rate and origin, freezes on pause, and clamps at duration",
            track.Position(now.AddSeconds(3)).TotalSeconds == 16
            && (track with { State = MediaState.Paused }).Position(now.AddSeconds(30)).TotalSeconds == 10
            && track.Position(now.AddDays(1)) == track.Duration);
        check("Unknown position has no timeline and seeking respects advertised bounds",
            !(track with { PositionKnown = false }).HasTimeline && (track with { PositionKnown = false }).Position(now.AddMinutes(2)) == TimeSpan.Zero
            && (track with { MinSeek = TimeSpan.FromSeconds(30), MaxSeek = TimeSpan.FromSeconds(150) }).SeekTicks(1) == TimeSpan.FromSeconds(150).Ticks);

        var lrc = Lyrics.Parse("[offset:-500]\n[00:02.00][00:06.25]同一行\n[00:20]后一行", null, 210, "test");
        check("LRC parses multiple timestamps and offsets, showing intro before first line",
            lrc.Synced && lrc.Lines.Count == 3 && lrc.Lines[0].Seconds == 1.5 && lrc.Lines[1].Seconds == 5.75 && lrc.At(0).Current == "♪");
        check("Long lyric lines stay visible until the next timestamp",
            lrc.At(10.75).Current == "同一行" && lrc.At(19.499).Current == "同一行" && lrc.At(19.5).Current == "后一行");
        var timed = Lyrics.Parse("[03:17.552]<03:17.552>我<03:17.855>也<03:18.143>可<03:18.479>以 <03:19.000>", null, 252, "test");
        check("LRC word timing tags strip from text and drive per-word karaoke sweep and rest",
            timed.Lines.Count == 1 && timed.Lines[0].Text == "我也可以" && Math.Abs(timed.Lines[0].Seconds - 197.552) < 0.001
            && timed.Lines[0].Words is { Count: 4 } words && words.Select(w => w.Count).SequenceEqual([1, 1, 1, 1])
            && Math.Abs(words[3].Time - 198.479) < 0.001
            && timed.Karaoke(197.6).Sweep is { Rest: 1 } start && Math.Abs(start.Sung - .16) < .01 && Math.Abs(start.Rate - 3.3) < .01
            && timed.Karaoke(198.2).Sweep.Rest == 3 && Math.Abs(timed.Karaoke(198.2).Sweep.Sung - 2.17) < .01
            && timed.Karaoke(200).Sweep.Sung == 4);
        check("A textless end tag bounds the last word's duration",
            timed.Lines[0].Words is { Count: 4 } four && Math.Abs(four[3].Duration - (199 - 198.479)) < 0.001
            && Math.Abs(timed.Karaoke(198.7).Sweep.Sung - 4) > 0.1 && timed.Karaoke(199).Sweep.Sung == 4);
        var prefixedLine = Lyrics.Parse("[00:01]前<00:02>后", null, 10, "test").Lines.Single();
        var offsetLyrics = Lyrics.Parse("[offset:-1000]\n[00:02]<00:02>甲<00:03>乙", null, 20, "test");
        var offsetLine = offsetLyrics.Lines.Single();
        check("LRC prefixed text rides on the first word and word times inherit the line offset",
            prefixedLine.Text == "前后" && prefixedLine.Words is { Count: 1 } p && p[0].Count == 2 && Math.Abs(p[0].Time - 2) < 0.001
            && offsetLine.Words is { Count: 2 } offsetWords && Math.Abs(offsetWords[0].Time - 1) < 0.001 && Math.Abs(offsetWords[1].Time - 2) < 0.001
            && offsetLyrics.Karaoke(1.2).Sweep.Sung is > 0 and < 1);

        var yrc = Lyrics.ParseYrc("[11470,2080](11470,300,0)被(11700,300,0)我(12000,200,0)弄(12200,260,0)丢\n[15300,6200](15300,634,0)爱(15934,366,0)情(17000,400,0)像(17370,370,0)游", 210, "网易云音乐");
        check("NetEase YRC parses millisecond tokens on the song clock and respects word duration",
            yrc.Synced && yrc.Lines.Select(l => l.Text).SequenceEqual(["被我弄丢", "爱情像游"])
            && yrc.Lines[1].Words is { Count: 4 } yrcWords && Math.Abs(yrcWords[2].Time - 17.0) < 0.001
            && Math.Abs(yrcWords[1].Duration - 366 / 1000d) < 0.001
            && Math.Abs(yrc.Karaoke(11.999).Sweep.Sung - 1.997) < .01 && Math.Abs(yrc.Karaoke(12.4).Sweep.Sung - 3.77) < .01
            && yrc.Karaoke(16.0).Sweep is { Rest: 2 } sungWord && Math.Abs(sungWord.Sung - 1.18) < .01 && Math.Abs(sungWord.Rate - 2.73) < .01
            && yrc.Karaoke(16.5).Sweep == new LyricSweep(2, 0, 2));
        var yrcLrc = Lyrics.ParseYrc("[00:11.470]被我弄丢", 60, "test");
        check("An LRC row mixed into the YRC field is kept as a line without words",
            yrcLrc.Lines is [{ Seconds: 11.470, Text: "被我弄丢" }] && yrcLrc.Lines[0].Words is null);

        var gap = Lyrics.Parse("[00:02]长句\n[00:14]\n[00:20]下一句", null, 40, "网易云音乐");
        check("Timestamped blank lines start an instrumental gap and backward seek restores the lyric",
            gap.At(13.999).Current == "长句" && gap.At(14).Current == "♪" && gap.At(19.999).Current == "♪"
            && gap.At(20).Current == "下一句" && gap.At(16).Current == "♪" && gap.At(8).Current == "长句");
        var pauses = Lyrics.Parse("[00:02]一句\n[00:05.59]\n[00:06.20]二句\n[00:10]\n[00:15]三句\n[00:18]\n[00:18.50]\n[00:19]四句\n[00:22]", null, 30, "QueMusic");
        check("Blank lines shorter than the gap threshold keep the preceding line visible",
            pauses.Lines.Select(l => l.Text).SequenceEqual(["一句", "二句", "", "三句", "四句", ""])
            && pauses.At(5.8).Current == "一句" && pauses.At(12).Current == "♪" && pauses.At(18.7).Current == "三句" && pauses.At(25).Current == "♪");
        check("Timestamped lyrics require a real playback position and duration to synchronize",
            lrc.CanSynchronize(track) && !lrc.CanSynchronize(track with { PositionKnown = false }) && !lrc.CanSynchronize(track with { End = TimeSpan.Zero }));
        var plain = Lyrics.Parse(null, "甲\n乙", 100, "test");
        check("Plain lyrics retain text without fabricating timestamps or synchronizing",
            !plain.Synced && plain.Lines.Select(l => l.Text).SequenceEqual(["甲", "乙"]) && plain.Lines.All(l => l.Seconds == 0)
            && !plain.CanSynchronize(track) && plain.At(0).Current == "" && plain.At(60).Current == "");
        var netease = Lyrics.Parse("[00:00.00] 作曲 : Yiruma\n[00:05.00]纯音乐，请欣赏\n", null, 200, "网易云音乐");
        var qq = Lyrics.Parse("[00:00:00]此歌曲为没有填词的纯音乐，请您欣赏", null, 200, "QQ 音乐");
        var sung = Lyrics.Parse("[00:00.00] 作曲 : 某人\n[00:05.00]纯音乐，请欣赏\n[00:12.00]第一句歌词", null, 200, "test");
        check("Instrumental notices mark instrumental tracks unless accompanied by sung lyrics",
            netease is { Instrumental: true, Lines.Count: 0 } && qq is { Instrumental: true, Lines.Count: 0 }
            && netease.At(30).Current == "♪" && Lyrics.Parse(null, "作曲：某人\n纯音乐，请欣赏", 200, "test").Instrumental
            && !sung.Instrumental && sung.Lines.Count == 3 && !gap.Instrumental);

        var song = Lyrics.Parse("[00:01]一\n[00:02]二\n[00:03]三\n[00:04]四\n[00:05]五", null, 10, "test");
        check("Lyric window returns surrounding lines in order and empty for plain lyrics",
            song.Around(3.5, 2, 2) is { Current: "三", Before: ["一", "二"], After: ["四", "五"] }
            && song.Around(1.5, 2, 3) is { Current: "一", Before: [], After: ["二", "三", "四"] }
            && song.Around(5.5, 1, 2) is { Current: "五", Before: ["四"], After: [] }
            && song.Around(0, 2, 1) is { Current: "♪", Before: [], After: ["一"] }
            && song.At(3.5) == ("二", "三", "四") && song.At(0) == ("", "♪", "一") && plain.Around(0, 2, 2) == LyricWindow.Empty);
        var hold = new LyricHold();
        check("LyricHold suppresses small backward jitter and follows real seeks (issue 263)",
            song.At(3.1, hold).Current == "三" && song.At(2.9, hold).Current == "三" && song.Around(2.2, 1, 1, hold).Current == "三"
            && song.At(3.2, hold).Current == "三" && song.At(1.4, hold).Current == "一" && song.At(4.2, hold).Current == "四" && song.At(1, hold).Current == "一");
        var fresh = Lyrics.Parse("[00:01]一\n[00:02]二\n[00:03]三\n[00:04]四\n[00:05]五", null, 10, "test");
        check("LyricHold resets on new lyrics and never advances a line early",
            song.At(4.5, hold).Current == "四" && fresh.At(2.5, hold).Current == "二" && fresh.At(3.5, hold).Current == "三");

        using var handler = new LyricsHandler(); using var http = new HttpClient(handler); using var service = new LyricsService(http);
        bool disabledEmpty = (await service.FindAsync(track, false, default)).Lines.Count == 0 && handler.Calls == 0;
        var result = await service.FindAsync(track, true, default);
        int calls = handler.Calls;
        await service.FindAsync(track, true, default);
        check("LyricsService sends identified unauthenticated requests and caches repeated lookups",
            result.Lines.Count == 1 && handler.Lrclib == 1 && handler.Identified && !handler.Authorization && handler.Calls == calls);
        using var canceled = new CancellationTokenSource(); canceled.Cancel(); bool cancelled = false;
        try { await service.FindAsync(track with { Title = "另一首" }, true, canceled.Token); } catch (OperationCanceledException) { cancelled = true; }
        var nativeLyrics = await service.FindAsync(track with { EmbeddedLyrics = "[00:02]播放器提供的完整歌词" }, true, default);
        check("Disabled, cancelled, and embedded-lyric lookups issue no online requests",
            disabledEmpty && cancelled && nativeLyrics.At(2).Current == "播放器提供的完整歌词" && handler.Calls == calls);

        using var versioned = new NeteaseLyricHandler(); using var versionedHttp = new HttpClient(versioned); using var versionedService = new LyricsService(versionedHttp);
        var firstVersion = await versionedService.FindAsync(track with { Source = "NetEase", SongId = "netease:2692035029" }, true, default);
        using var lineOnly = new NeteaseLyricHandler { WordTimed = false }; using var lineOnlyHttp = new HttpClient(lineOnly); using var lineOnlyService = new LyricsService(lineOnlyHttp);
        var lineOnlyLyrics = await lineOnlyService.FindAsync(track with { Source = "NetEase", SongId = "netease:2692035029" }, true, default);
        check("NetEase v1 lyrics fetch word timing in one request and fall back to plain LRC when absent",
            firstVersion.Lines.Select(l => l.Text).SequenceEqual(["逐字歌词"]) && firstVersion.Lines[0].Words is { Count: 3 }
            && Math.Abs(firstVersion.Karaoke(0.8).Sweep.Sung - 1.17) < .01
            && NeteaseLyricRequests(versioned).Count == 1 && NeteaseLyricRequests(versioned).All(u => !u.Contains("lv=1") && !u.Contains("yv=1") && u.Contains("yv=-1"))
            && lineOnlyLyrics.At(1.5).Current == "first" && lineOnlyLyrics.Lines[0].Words is null && NeteaseLyricRequests(lineOnly).Count == 1);
        // The other providers are asked at the same time (LyricsService.FindAll); only NetEase's lyric requests are counted.
        static List<string> NeteaseLyricRequests(NeteaseLyricHandler handler) =>
            [.. handler.Requested.Where(u => u.StartsWith("https://music.163.com/api/song/lyric?", StringComparison.Ordinal))];

        async Task<(Lyrics Lyrics, List<Uri> Requested)> Served(Func<Uri, HttpResponseMessage> reply)
        {
            using var served = new ReplyHandler(uri => uri.Host == "lrclib.net" ? reply(uri) : new(HttpStatusCode.NotFound)); using var servedHttp = new HttpClient(served); using var servedService = new LyricsService(servedHttp);
            return (await servedService.FindAsync(track, true, default), served.Requested);
        }
        const string LrclibReply = "{\"trackName\":\"测试曲目\",\"artistName\":\"测试歌手\",\"duration\":200,\"syncedLyrics\":\"[00:01]歌词\"}";
        using var cloudyHandler = new ReplyHandler(uri =>
        {
            if (uri.Host == "music.163.com" && uri.AbsolutePath == "/api/song/lyric" && uri.Query.StartsWith("?id=2692035029&", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"lrc":{"lyric":"[00:01]指定版本"}}""") };
            return uri.Host == "lrclib.net" ? new(HttpStatusCode.OK) { Content = new StringContent(LrclibReply) } : new(HttpStatusCode.NotFound);
        });
        using var cloudyHttp = new HttpClient(cloudyHandler);
        using var cloudyService = new LyricsService(cloudyHttp);
        var cloudy = track with { Source = "Cloudy", SongId = "cloudy:2692035029" };
        var otherRecording = cloudy with { SongId = "cloudy:42" };
        check("The music page refreshes its bound controls when only Cloudy's recording ID changes",
            cloudy.SongKey == otherRecording.SongKey && cloudy.SongCacheKey != otherRecording.SongCacheKey &&
            cloudy.SongCacheKey == (cloudy with { ReportedPosition = TimeSpan.FromSeconds(45) }).SongCacheKey);
        await cloudyService.FindAsync(cloudy, false, default);
        check("Cloudy sends no lyric requests when lyrics are disabled", cloudyHandler.Requested.Count == 0);
        var exact = await cloudyService.FindAsync(cloudy, true, default);
        check("Cloudy's NetEase ID selects the exact recording over a matching title", exact.At(1.5).Current == "指定版本"
            && !cloudyHandler.Requested.Any(uri => uri.Host == "music.163.com" && uri.AbsolutePath.Contains("search")));
        var incomplete = await cloudyService.FindAsync(cloudy with { Artist = "", End = TimeSpan.Zero }, true, default);
        check("Cloudy's NetEase ID works before artist and duration arrive", incomplete.At(1.5).Current == "指定版本");
        var fallback = await cloudyService.FindAsync(otherRecording, true, default);
        check("A different Cloudy ID with the same title falls back when NetEase has no lyrics", fallback.At(1.5).Current == "歌词"
            && cloudyHandler.Requested.Any(uri => uri.Query.StartsWith("?id=42&", StringComparison.Ordinal)));
        int exactRequests = cloudyHandler.Requested.Count(uri => uri.AbsolutePath == "/api/song/lyric");
        foreach (string songId in new[] { "cloudy:-42", "cloudy:0", "" })
        {
            var searched = await cloudyService.FindAsync(cloudy with { SongId = songId }, true, default);
            check($"Cloudy uses metadata for '{songId}' without an exact lyric request", searched.At(1.5).Current == "歌词"
                && cloudyHandler.Requested.Count(uri => uri.AbsolutePath == "/api/song/lyric") == exactRequests);
        }

        using var neteaseOnly = new ReplyHandler(uri =>
        {
            if (uri.Host != "music.163.com") return new(HttpStatusCode.NotFound);
            string json = uri.AbsolutePath == "/api/search/get/web"
                ? """{"result":{"songs":[{"id":42,"name":"测试曲目","artists":[{"name":"测试歌手"}],"duration":200000},{"id":43,"name":"测试曲目","artists":[{"name":"测试歌手"}],"duration":200000}]}}"""
                : uri.Query.StartsWith("?id=43&", StringComparison.Ordinal) ? """{"lrc":{"lyric":"[00:01]另一个匹配版本"}}"""
                : uri.Query.StartsWith("?id=44&", StringComparison.Ordinal) ? """{"pureMusic":true}""" : "{}";
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        using var neteaseHttp = new HttpClient(neteaseOnly);
        using var neteaseService = new LyricsService(neteaseHttp);
        var fromSearch = await neteaseService.FindAsync(otherRecording, true, default);
        check("After an exact Cloudy miss, NetEase alone can supply a matching recording without retrying the original ID",
            fromSearch.At(1.5).Current == "另一个匹配版本" && neteaseOnly.Requested.Where(uri => uri.Host == "music.163.com")
                .Select(uri => uri.AbsolutePath.Contains("search") ? "search" : uri.Query.Split('&')[0]).SequenceEqual(["?id=42", "search", "?id=43"]));
        var instrumental = await neteaseService.FindAsync(cloudy with { SongId = "cloudy:44" }, true, default);
        var unsearchable = await neteaseService.FindAsync(otherRecording with { Artist = "", End = TimeSpan.Zero }, true, default);
        check("An exact instrumental or insufficient search metadata both suppress the NetEase fallback",
            instrumental.Instrumental && unsearchable.Lines.Count == 0 && neteaseOnly.Requested.Count(uri => uri.AbsolutePath == "/api/search/get/web") == 1);

        HttpResponseMessage Moved(string location) { var moved = new HttpResponseMessage(HttpStatusCode.Found); moved.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute); return moved; }
        var sameHost = await Served(uri => uri.AbsolutePath == "/moved" ? new(HttpStatusCode.OK) { Content = new StringContent(LrclibReply) } : Moved("/moved"));
        var elsewhere = await Served(uri => uri.Host == "lrclib.net" ? Moved("https://lyrics.example/get") : new(HttpStatusCode.OK) { Content = new StringContent(LrclibReply) });
        var downgrade = await Served(uri => uri.Scheme == "https" ? Moved("http://lrclib.net/get") : new(HttpStatusCode.OK) { Content = new StringContent(LrclibReply) });
        var loop = await Served(uri => Moved("/again"));
        check("Lyrics redirects follow same-host HTTPS only and stop after bounded hops",
            sameHost.Lyrics.Lines.Count == 1 && sameHost.Requested.Where(uri => uri.Host == "lrclib.net").ElementAt(1).ToString() == "https://lrclib.net/moved"
            && elsewhere.Lyrics.Lines.Count == 0 && elsewhere.Requested.All(uri => uri.Host != "lyrics.example")
            && downgrade.Requested.All(uri => uri.Scheme == "https")
            && loop.Lyrics.Lines.Count == 0 && loop.Requested.Count(uri => uri.Host == "lrclib.net") <= 3 * 2);

        string padded = LrclibReply.Insert(1, "\"pad\":\"" + new string('x', LyricsService.MaxResponseBytes) + "\",");
        var large = await Served(_ => new(HttpStatusCode.OK) { Content = new StringContent(padded) });
        var undeclared = await Served(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(padded))) });
        var bom = await Served(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(LrclibReply)]) });
        check("Lyrics responses over the size limit are rejected (declared or streamed), while BOM under limit succeeds",
            large.Lyrics.Lines.Count == 0 && undeclared.Lyrics.Lines.Count == 0 && bom.Lyrics.Lines.Count == 1);

        await QqLyricsTests.Run(check);
        await LyricMatchTests.Run(check);
    }

    private static void SeekPreview(Action<string, bool> check)
    {
        var now = DateTimeOffset.UtcNow;
        var track = new MediaTrack { Id = "qq", SongId = "qq:one", Title = "Song", Artist = "Artist", State = MediaState.Playing,
            CanSeek = true, End = TimeSpan.FromSeconds(200), ReportedPosition = TimeSpan.FromSeconds(60), PositionAt = now.AddSeconds(-1) };
        var preview = new MediaSeekPreview();
        preview.Begin(track, .45, now);
        var stale = track with { ReportedPosition = TimeSpan.FromSeconds(61), PositionAt = now.AddSeconds(1) };
        var oldTarget = track with { ReportedPosition = TimeSpan.FromSeconds(90) };
        var confirmed = track with { ReportedPosition = TimeSpan.FromSeconds(90.2), PositionAt = now.AddSeconds(1.2) };
        bool forwardOk = preview.Position(track, now.AddSeconds(1)).TotalSeconds == 91
            && preview.Position(stale, now.AddSeconds(1)).TotalSeconds == 91 && preview.Pending is not null
            && preview.Position(oldTarget, now.AddSeconds(1)).TotalSeconds == 91 && preview.Pending is not null
            && Math.Abs(preview.Position(confirmed, now.AddSeconds(1.8)).TotalSeconds - 90.8) < .001 && preview.Pending is null;
        preview.Begin(track, .1, now);
        check("Seek preview holds forward/backward targets against stale samples, plays on from them, and confirms on fresh progress",
            forwardOk && preview.Position(stale, now.AddSeconds(1)).TotalSeconds == 21);

        var first = preview.Begin(track, .65, now);
        var second = preview.Begin(track, .2, now.AddMilliseconds(100));
        bool earlierBlocked = !preview.Cancel(first) && ReferenceEquals(preview.Pending, second);
        preview.Observe(track with { ReportedPosition = TimeSpan.FromSeconds(130), PositionAt = now.AddMilliseconds(200) }, now.AddMilliseconds(200));
        bool earlierConfirmBlocked = preview.Pending == second && Math.Abs(preview.Position(stale, now.AddSeconds(1)).TotalSeconds - 40.9) < .001;
        check("Overlapping seeks isolate earlier failure/confirmation and restore progress when latest cancels",
            earlierBlocked && earlierConfirmBlocked && preview.Cancel(second) && preview.Position(track, now).TotalSeconds == 61);

        var paused = track with { State = MediaState.Paused };
        preview.Begin(paused, .45, now);
        var pausedConfirmed = paused with { ReportedPosition = TimeSpan.FromSeconds(90), PositionAt = now.AddSeconds(2) };
        check("Paused seek stays stationary before and after confirmation",
            preview.Position(paused, now.AddSeconds(2)).TotalSeconds == 90
            && preview.Position(pausedConfirmed, now.AddSeconds(3)).TotalSeconds == 90 && preview.Pending is null);

        bool cleared = true;
        foreach (var changed in new MediaTrack?[] { null, track with { SongId = "qq:two" }, track with { CanSeek = false } })
        {
            preview.Begin(track, .45, now); preview.Observe(changed, now.AddSeconds(1));
            cleared &= preview.Pending is null;
        }
        check("Source, song or capability changes clear pending seek", cleared);

        preview.Begin(track, .45, now);
        check("An unconfirmed seek expires and restores the player's position",
            preview.Position(stale, now.AddSeconds(5)) == stale.Position(now.AddSeconds(5)) && preview.Pending is null);

        var near = track with { ReportedPosition = TimeSpan.FromSeconds(89), PositionAt = now.AddMilliseconds(-100) };
        preview.Begin(near, .45, now);
        check("Clock extrapolation reaching the target cannot confirm a seek, though the target plays on meanwhile",
            preview.Position(near, now.AddSeconds(2)).TotalSeconds == 92 && preview.Pending is not null);

        var bounded = track with { Start = TimeSpan.FromSeconds(10), End = TimeSpan.FromSeconds(210), MaxSeek = TimeSpan.FromSeconds(150) };
        preview.Begin(bounded, 1, now);
        check("Seek preview respects native seek bounds and timeline origin", preview.Position(bounded, now).TotalSeconds == 140);
    }

    private static void MarqueeAndTitle(Action<string, bool> check)
    {
        var title = new MarqueeCycle(48, 24, 6, .05);
        int laps = MemoryPlan.Balanced.ScrollLaps;
        double finished = laps * title.Period;
        check("MarqueeCycle stops at its starting position after the final lap",
            !title.Done(finished - .01, laps) && title.Done(finished, laps) && title.Shift(title.Played(finished, laps)) == 0);
        check("MarqueeCycle counts the laps it is given: one lap ends after one period",
            !title.Done(title.Period - .01, 1) && title.Done(title.Period, 1) && !title.Done(title.Period, 3) && title.Played(title.Period, 1) == 0);

        const double room = 258, scale = 1.5;
        check("MusicTitleFit scrolls only on visible overflow and ignores NaN measurements",
            MusicTitleFit.Overflow(room + 1e-4, room, scale) == 0 && MusicTitleFit.Overflow(room + 1 / scale, room, scale) > 0
            && MusicTitleFit.Overflow(double.NaN, room, scale) == 0);

        double equalizer = MusicTitleFit.EqualizerWidth(MusicMetrics.At(1).Equalizer, 20);
        double inset = MusicTitleFit.CenteredInset(equalizer);
        check("MusicTitleFit centers title beside equalizer with clamp and gives screen reader full title and artist",
            inset * 2 + MusicTitleFit.CenteredRoom(320, equalizer) == 320 && MusicTitleFit.CenteredRoom(40, 117) == 0
            && MusicTitleFit.ReadAs("夜曲", " · IGN China").EndsWith("夜曲 · IGN China"));
    }

    private static void WashField(Action<string, bool> check)
    {
        // An 8x4 picture: centre square is columns 2-5 (left half red, right half blue, green outside).
        int width = 8, height = 4, stride = width * 4;
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                (byte b, byte g, byte r) = x < 2 || x > 5 ? ((byte)0, (byte)255, (byte)0) : x < 4 ? ((byte)0, (byte)0, (byte)255) : ((byte)255, (byte)0, (byte)0);
                pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255;
            }
        var cells = MusicWashField.Cells(pixels, width, height, stride, 2);
        var mixed = new byte[] { 0, 0, 200, 255, 0, 0, 100, 255, 0, 0, 200, 255, 0, 0, 100, 255 };
        var one = MusicWashField.Cells(mixed, 2, 2, 8, 1);
        check("Wash field crops to the centre square and averages each cell's pixels",
            cells.Length == 16 && cells[1] == 0 && cells[5] == 0 && cells[9] == 0 && cells[13] == 0
            && cells[2] == 255 && cells[0] == 0 && cells[4] == 255 && cells[6] == 0 && cells[3] == 255 && cells[7] == 255
            && one[2] == 150 && one[3] == 255);

        var clear = new byte[] { 0, 0, 200, 255, 0, 0, 0, 0, 0, 0, 200, 255, 0, 0, 0, 0 };
        var faded = MusicWashField.Cells(clear, 2, 2, 8, 1);
        var tiny = MusicWashField.Cells(new byte[] { 10, 20, 30, 255 }, 1, 1, 4, 4);
        check("Wash field preserves colour across transparent pixels and handles 1x1 or empty inputs",
            faded[2] == 200 && faded[3] == 128 && tiny.Length == 64 && tiny[60] == 10 && tiny[62] == 30 && tiny[63] == 255
            && MusicWashField.Cells([], 0, 0, 0).All(v => v == 0));

        var ring = MusicWashField.Padded(cells, 2);
        check("Wash field padding repeats the edge cells", ring.Length == 64
            && ring.AsSpan(0, 4).SequenceEqual(cells.AsSpan(0, 4)) && ring.AsSpan(3 * 4, 4).SequenceEqual(cells.AsSpan(4, 4))
            && ring.AsSpan((1 * 4 + 1) * 4, 4).SequenceEqual(cells.AsSpan(0, 4)) && ring.AsSpan((3 * 4 + 3) * 4, 4).SequenceEqual(cells.AsSpan(12, 4)));
    }

    private sealed class ReplyHandler(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public readonly List<Uri> Requested = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requested) Requested.Add(request.RequestUri!);
            return Task.FromResult(reply(request.RequestUri!));
        }
    }

    private static void PageLayout(Action<string, bool> check)
    {
        const double width = 560;
        var waiting = MusicLayout.Calculate(width, 280, false, true, lyricsExpected: true);
        var playing = MusicLayout.Calculate(width, 280, true, true, lyricsExpected: true);
        var columns = playing.Columns(true);
        var withoutTimeline = MusicLayout.Calculate(width, 280, true, false);
        check("Music page layout keeps header/cover stable while loading lyrics, handles missing artwork, and frees progress row without timeline",
            waiting.HeaderHeight == playing.HeaderHeight && waiting.CoverY == playing.CoverY
            && waiting.LyricLines == 0 && playing.LyricLines > 0
            && columns is { Cover: 0, SideCover: 0, InfoWidth: > 0, LyricLines: > 0 }
            && withoutTimeline.ProgressHeight == 0);

        // Shrinking the panel used to make a third lyric line reappear between two shorter layouts.
        var previous = MusicLayout.Calculate(width, DeckPages.MaxHeight, true, true);
        double? heightWithExtraLine = null;
        for (double height = DeckPages.MaxHeight - 1; height >= DeckPages.MinHeight; height--)
        {
            var next = MusicLayout.Calculate(width, height, true, true);
            if (next.LyricLines > previous.LyricLines || next.Columns(true).LyricLines > previous.Columns(true).LyricLines
                || next.LyricOthers > previous.LyricOthers)
            {
                heightWithExtraLine = height;
                break;
            }
            previous = next;
        }
        check("Shrinking the music page never brings a lyric line back"
            + (heightWithExtraLine is { } h ? $" (height {h})" : ""), heightWithExtraLine is null);
    }

    private sealed class NeteaseLyricHandler : HttpMessageHandler
    {
        public readonly List<string> Requested = [];
        public bool WordTimed { get; init; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString(); Requested.Add(url);
            if (!url.StartsWith("https://music.163.com/api/song/lyric?", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            static bool Held(string url, string name) => System.Text.RegularExpressions.Regex.Match(url, $@"[?&]{name}=(-?\d+)") is { Success: true } held && int.Parse(held.Groups[1].Value) >= 1;
            string lyric = Held(url, "lv") ? "" : "[00:01]first";
            string yrc = !WordTimed || Held(url, "yv") ? "" : "[0,0](0,0,0)逐(700,600,0)字(1300,600,0)歌词";
            var body = $"{{\"lrc\":{{\"version\":1,\"lyric\":\"{lyric}\"}},\"yrc\":{{\"version\":1,\"lyric\":\"{yrc}\"}},\"code\":200}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class LyricsHandler : HttpMessageHandler
    {
        public int Calls, Lrclib; public bool Identified = true, Authorization;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; Identified &= request.Headers.UserAgent.ToString().Contains("BrimDeck"); Authorization |= request.Headers.Authorization is not null;
            if (request.RequestUri!.Host != "lrclib.net") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Lrclib++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"trackName\":\"测试曲目\",\"artistName\":\"测试歌手\",\"duration\":200,\"syncedLyrics\":\"[00:01]歌词\"}") });
        }
    }

    private static void CompactLayout(Action<string, bool> check)
    {
        var narrow = CompactMusicLayout.Calculate(178, 1, true, 4, true, 33);
        var wide = CompactMusicLayout.Calculate(400, 1, true, 4, true, 33);
        var empty = CompactMusicLayout.Calculate(double.NaN, 1, true, 4, true, 33);
        check("Compact music row rotates rings when narrow, expands when wide, and zeroes NaN width",
            narrow.ScrollRings && wide.VisibleRings == 4 && !wide.ScrollRings && wide.TextWidth > narrow.TextWidth
            && empty.TextWidth == 0 && empty.RingWidth == 0);

        // Regression: crossing the old all-rings threshold by 1 DIP must move rings/lyric by at most 1 DIP.
        double sideRegions = 28 + 26;
        var before = CompactMusicLayout.Calculate(sideRegions + 175, 1, true, 6, true, 0);
        var after = CompactMusicLayout.Calculate(sideRegions + 176, 1, true, 6, true, 0);
        check("One DIP across the old all-rings threshold moves rings and lyric by at most one DIP",
            Math.Abs(after.RingWidth - before.RingWidth) <= 1 && Math.Abs(after.TextWidth - before.TextWidth) <= 1 && before.ScrollRings && after.ScrollRings);

        check("Music backdrop suppresses preview, high contrast, non-music pages, and collapsed Line style",
            MusicBackdropRules.ActiveMode(preview: true, highContrast: false, expanded: true, isMusicPage: true, CompactStyle.Notch, MusicBackdrop.Cover, MusicBackdrop.Glow) == MusicBackdrop.None
            && MusicBackdropRules.ActiveMode(preview: false, highContrast: true, expanded: true, isMusicPage: true, CompactStyle.Notch, MusicBackdrop.Cover, MusicBackdrop.Glow) == MusicBackdrop.None
            && MusicBackdropRules.ActiveMode(preview: false, highContrast: false, expanded: true, isMusicPage: false, CompactStyle.Notch, MusicBackdrop.Cover, MusicBackdrop.Glow) == MusicBackdrop.None
            && MusicBackdropRules.ActiveMode(preview: false, highContrast: false, expanded: true, isMusicPage: true, CompactStyle.Line, MusicBackdrop.Cover, MusicBackdrop.Glow) == MusicBackdrop.Cover
            && MusicBackdropRules.ActiveMode(preview: false, highContrast: false, expanded: false, isMusicPage: true, CompactStyle.Line, MusicBackdrop.Cover, MusicBackdrop.Glow) == MusicBackdrop.None
            && MusicBackdropRules.ActiveMode(preview: false, highContrast: false, expanded: false, isMusicPage: false, CompactStyle.Notch, MusicBackdrop.Cover, MusicBackdrop.Glow) == MusicBackdrop.Glow
            && MusicBackdropRules.ActiveMode(preview: false, highContrast: false, expanded: false, isMusicPage: false, CompactStyle.Capsule, MusicBackdrop.None, MusicBackdrop.Cover) == MusicBackdrop.Cover);
        check("Music backdrop opacity tracks surface transparency and clamps to [0, 1]",
            MusicBackdropRules.TargetOpacity(MusicBackdrop.None, 0) == 0
            && Math.Abs(MusicBackdropRules.TargetOpacity(MusicBackdrop.Cover, 0) - 1) < 1e-9
            && Math.Abs(MusicBackdropRules.TargetOpacity(MusicBackdrop.Glow, 40) - 0.6) < 1e-9
            && MusicBackdropRules.TargetOpacity(MusicBackdrop.Cover, 100) == 0
            && MusicBackdropRules.TargetOpacity(MusicBackdrop.Glow, 150) == 0
            && Math.Abs(MusicBackdropRules.TargetOpacity(MusicBackdrop.Glow, -20) - 1) < 1e-9);
    }
}
