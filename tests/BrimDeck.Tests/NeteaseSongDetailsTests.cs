using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class NeteaseSongDetailsTests
{
    internal static async Task Run(Action<string, bool> check)
    {
        Parse(check);
        Fill(check);
        await Lookup(check);
    }

    private static JsonElement Json(string value) { using var doc = JsonDocument.Parse(value); return doc.RootElement.Clone(); }

    private const string Detail = """
        {"id":26598946,"name":"山丘","duration":405800,
         "artists":[{"name":"李宗盛"},{"name":"某艺人"}],
         "album":{"name":"山丘","picUrl":"https://p1.music.126.net/cover.jpg"}}
        """;

    private static void Parse(Action<string, bool> check)
    {
        var details = NeteaseSongDetails.Parse(Json(Detail), "26598946");
        var noCover = NeteaseSongDetails.Parse(Json("""{"id":1,"name":"a","artists":[],"album":{"name":"b","picUrl":""}}"""), "1");
        check("song/detail parses artwork, artists, album, duration, and keeps empty cover null",
            details is { Id: "26598946", Name: "山丘", Artist: "李宗盛 / 某艺人", Album: "山丘", CoverUrl: "https://p1.music.126.net/cover.jpg" }
            && Math.Abs(details.DurationSeconds - 405.8) < .001
            && noCover is { CoverUrl: null, Artist: "" });
        check("song/detail rejects mismatched IDs and malformed payloads without throwing",
            NeteaseSongDetails.Parse(Json(Detail), "999") is null
            && NeteaseSongDetails.Parse(Json("""{"id":"x"}"""), "1") is null
            && NeteaseSongDetails.Parse(Json("{}"), "1") is null);
    }

    private static void Fill(Action<string, bool> check)
    {
        var playing = new MediaTrack { Title = "山丘", Artist = "", Album = "", SongId = "netease:26598946", State = MediaState.Playing,
            ReportedPosition = TimeSpan.FromSeconds(12), PositionAt = DateTimeOffset.UtcNow, CanSeek = true };
        var details = NeteaseSongDetails.Parse(Json(Detail), "26598946")!;
        var filled = MediaRouting.FillDetails(playing, details);
        var kept = new MediaTrack { Title = "山丘", Artist = "李宗盛", Album = "原专辑", SongId = "netease:26598946" };
        var keptFilled = MediaRouting.FillDetails(kept, details);
        check("FillDetails fills empty NetEase artist/album without overwriting existing fields, mismatched IDs, or other players",
            filled is { Title: "山丘", Artist: "李宗盛 / 某艺人", Album: "山丘", State: MediaState.Playing, CanSeek: true }
            && filled.ReportedPosition == playing.ReportedPosition && filled.PositionAt == playing.PositionAt && filled.SongId == playing.SongId
            && keptFilled is { Artist: "李宗盛", Album: "原专辑" }
            && MediaRouting.FillDetails(playing, null) == playing
            && MediaRouting.FillDetails(playing with { SongId = "netease:999" }, details).Artist == ""
            && MediaRouting.FillDetails(playing with { SongId = "qq:1", Artist = "" }, details).Artist == "");

        check("OnlyDetailsFilled preserves lyrics when filling blanks and triggers relookup on real track changes",
            MediaRouting.OnlyDetailsFilled(playing, filled) && MediaRouting.OnlyDetailsFilled(playing, playing)
            && !MediaRouting.OnlyDetailsFilled(playing, filled with { Title = "别的歌" })
            && !MediaRouting.OnlyDetailsFilled(playing, filled with { SongId = "netease:1" })
            && !MediaRouting.OnlyDetailsFilled(playing, filled with { End = TimeSpan.FromSeconds(200) })
            && !MediaRouting.OnlyDetailsFilled(kept, kept with { Artist = "别人" })
            && !MediaRouting.OnlyDetailsFilled(playing with { SongId = "qq:1" }, filled with { SongId = "qq:1" }));
    }

    private sealed class Web(string body, HttpStatusCode status = HttpStatusCode.OK, bool fail = false) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (fail) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }

    private static async Task Lookup(Action<string, bool> check)
    {
        var web = new Web("{\"songs\":[" + Detail + "],\"code\":200}");
        using var service = new NeteaseSongDetailService(new HttpClient(web));
        var first = await service.GetAsync("26598946");
        var second = await service.GetAsync("26598946");
        check("NeteaseSongDetailService caches fetched details and exposes them synchronously via Known",
            first is { CoverUrl: "https://p1.music.126.net/cover.jpg" } && web.Calls == 1
            && second?.CoverUrl == first.CoverUrl && service.Known("26598946") is not null && service.Known("999") is null);

        var failing = new Web("", fail: true);
        using var offline = new NeteaseSongDetailService(new HttpClient(failing));
        bool failCooldown = await offline.GetAsync("1") is null && offline.Known("1") is null && await offline.GetAsync("1") is null && failing.Calls == 1;
        var empty = new Web("{\"songs\":[],\"code\":200}");
        using var missing = new NeteaseSongDetailService(new HttpClient(empty));
        bool emptyCooldown = await missing.GetAsync("1") is null && await missing.GetAsync("1") is null && missing.Known("1") is null && empty.Calls == 1;
        check("Network errors and empty replies return null, do not cache as Known, and cool down", failCooldown && emptyCooldown);
    }
}
