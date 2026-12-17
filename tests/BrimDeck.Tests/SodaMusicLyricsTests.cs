using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class SodaMusicLyricsTests
{
    // Soda Music's word-timed lyric: each word's time counts from its line's start.
    // Soda Music's IDs are 19 digits.
    private static string Id(int n) => "77093479203034747" + n.ToString("00");
    private static readonly string Two = Id(2);
    private const string Krc = "[1266,3439]<0,267,0>You <280,254,0>keep <534,253,0>on\n[4706,4399]<0,267,0>But <280,267,0>every";

    public static async Task Run(string root, Action<string, bool> check)
    {
        var parsed = LyricsService.ParseSodaKrc(Krc, 127);
        check("Soda Music KRC puts each word on the song's clock and keeps the lines' text",
            parsed.Source == LyricsService.SodaSource && parsed.Synced && parsed.Lines.Count == 2
            && parsed.Lines[0] is { Seconds: 1.266, Text: "You keep on" } && parsed.Lines[1].Text == "But every"
            && parsed.Lines[0].Words is [{ Time: 1.266, Count: 4, Duration: .267 }, { Time: 1.546, Count: 5 }, { Time: 1.8, Count: 2 }]);

        string folder = Path.Combine(root, "soda"); Directory.CreateDirectory(folder);
        string queue = Path.Combine(folder, "QueueCache");
        WriteQueue(queue, new
        {
            feed = new
            {
                lastPlayedKey = "track-" + Two,
                playables = new object[]
                {
                    Playable(Id(1), "Same Name", "Other Singer", 200000),
                    Playable(Id(2), "Same Name", "猫和老师", 127252),
                    Playable(Id(3), "Long Song", "猫和老师", 300000),
                },
            },
            list = new { playables = new object[] { Playable(Id(4), "Same Name", "猫和老师", 127000) } },
        });
        var entries = LyricsService.ReadSodaQueue(queue);
        var track = new MediaTrack { Source = LyricsService.SodaSource, Title = "Same Name", Artist = "猫和老师", End = TimeSpan.FromSeconds(127.252) };
        check("Soda Music's queue file is read, the last played song first, and the song is matched by title, artists and length",
            entries.Count == 4 && entries[0].Id == Two && entries[0].Artist == "猫和老师" && entries[0].Seconds == 127.252
            && LyricsService.SodaTrackId(track, entries) == Two
            && LyricsService.SodaTrackId(track with { Title = "Long Song" }, entries) == ""
            && LyricsService.ReadSodaQueue(Path.Combine(folder, "missing")).Count == 0);

        string broken = Path.Combine(folder, "Broken"); File.WriteAllBytes(broken, [.. "LUNA"u8, 1, 2, 3]);
        check("A Soda Music queue file that is not gzipped JSON gives no songs", LyricsService.ReadSodaQueue(broken).Count == 0);

        // LRCLIB has timed lyrics for the song as well, so which one is taken shows the order.
        string lrclib = JsonSerializer.Serialize(new { trackName = "Same Name", artistName = "猫和老师", duration = 127.252, syncedLyrics = "[00:01]LRCLIB" });
        string soda = JsonSerializer.Serialize(new { lyric = new { type = "krc", content = Krc } });
        using (var web = new Web(request => request.RequestUri!.Host switch { "api.qishui.com" => soda, "lrclib.net" => lrclib, _ => null }))
        using (var service = new LyricsService(web.Http, sodaQueueFile: () => queue))
        {
            var lyrics = await service.FindAsync(track, true, CancellationToken.None);
            check("A Soda Music song takes Soda Music's own lyrics by its ID first, though the other services are asked at the same time",
                lyrics.Source == LyricsService.SodaSource && lyrics.Lines.Count == 2
                && web.Seen.Any(url => url.AbsoluteUri == "https://api.qishui.com/luna/h5/seo_track?track_id=" + Two) && web.Seen.Any(url => url.Host == "lrclib.net"));
        }

        using (var web = new Web(request => request.RequestUri!.Host switch
            { "api.qishui.com" => JsonSerializer.Serialize(new { lyric = new { type = "krc", content = "" } }), "lrclib.net" => lrclib, _ => null }))
        using (var service = new LyricsService(web.Http, sodaQueueFile: () => queue))
        {
            var lyrics = await service.FindAsync(track, true, CancellationToken.None);
            check("A Soda Music song without its own lyrics takes another service's", lyrics.Source == "LRCLIB");
        }

        // Soda Music does not answer: LRCLIB's lyrics are taken once they have waited PreferredWait for it.
        using (var web = new Web(request => request.RequestUri!.Host == "lrclib.net" ? lrclib : null, hang: url => url.Host == "api.qishui.com"))
        using (var service = new LyricsService(web.Http, sodaQueueFile: () => queue))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var lyrics = await service.FindAsync(track, true, CancellationToken.None);
            var took = watch.Elapsed;
            check("A service that does not answer holds the others' lyrics back no longer than PreferredWait",
                lyrics.Source == "LRCLIB" && took >= LyricsService.PreferredWait - TimeSpan.FromMilliseconds(100) && took < LyricsService.PreferredWait + TimeSpan.FromSeconds(2));
        }

        // No service answers: the lookup ends at LookupLimit, as offline, so it is tried again.
        using (var web = new Web(_ => null, hang: _ => true))
        using (var service = new LyricsService(web.Http, sodaQueueFile: () => queue))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var lyrics = await service.FindAsync(track, true, CancellationToken.None);
            var took = watch.Elapsed;
            check("A lookup no service answers ends at LookupLimit and is told as offline",
                lyrics.Lines.Count == 0 && lyrics.Offline && took >= LyricsService.LookupLimit - TimeSpan.FromMilliseconds(100) && took < LyricsService.LookupLimit + TimeSpan.FromSeconds(2));
        }

        using (var web = new Web(_ => null))
        using (var service = new LyricsService(web.Http, sodaQueueFile: () => queue))
        {
            await service.FindAsync(track with { Source = "Spotify" }, true, CancellationToken.None);
            check("Another player's song is not looked up in Soda Music", web.Seen.All(url => url.Host != "api.qishui.com"));
        }
    }

    private static object Playable(string id, string name, string artist, int duration) =>
        new { key = "track-" + id, type = "track", track = new { id, name, duration, artists = new[] { new { id = "9", name = artist } } } };

    private static void WriteQueue(string path, object queues)
    {
        using var file = File.Create(path);
        file.Write("LUNA"u8);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        gzip.Write(JsonSerializer.SerializeToUtf8Bytes(queues));
    }

    // hang: requests that get no answer until they are cancelled, as from a site that is down.
    private sealed class Web(Func<HttpRequestMessage, string?> reply, Func<Uri, bool>? hang = null) : HttpMessageHandler
    {
        private readonly List<Uri> _urls = [];
        // The services are asked at once, so the requests are recorded under a lock.
        public Uri[] Seen { get { lock (_urls) return [.. _urls]; } }
        public HttpClient Http => _http ??= new HttpClient(this, disposeHandler: false);
        private HttpClient? _http;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_urls) _urls.Add(request.RequestUri!);
            if (hang?.Invoke(request.RequestUri!) == true) await Task.Delay(Timeout.Infinite, cancellationToken);
            return reply(request) is { } body
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        protected override void Dispose(bool disposing) { if (disposing) _http?.Dispose(); base.Dispose(disposing); }
    }
}
