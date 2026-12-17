using BrimDeck.Core;

internal static class MediaAppTargetTests
{
    internal static void Run(Action<string, bool> check)
    {
        check("ProcessName maps executables, paths (including ! in folders), browsers, and rejects custom or packaged IDs",
            MediaAppTarget.ProcessName("cloudmusic.exe") == "cloudmusic" && MediaAppTarget.ProcessName(@"D:\Tencent\QQMusic\QQMusic.exe") == "QQMusic"
            && MediaAppTarget.ProcessName("Chrome") == "chrome" && MediaAppTarget.ProcessName("MSEdge") == "msedge"
            && MediaAppTarget.ProcessName("foobar2000.exe") == "foobar2000"
            && MediaAppTarget.ProcessName("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App") == "AMPLibraryAgent"
            && MediaAppTarget.ProcessName(@"D:\Apps!\foobar2000.exe") == "foobar2000" && MediaAppTarget.ProcessName("D:/Apps!/foobar2000.exe") == "foobar2000"
            && MediaAppTarget.ProcessName("BroNekoX.QueMusic") == "" && MediaAppTarget.ProcessName("Vendor.Product.Player") == ""
            && MediaAppTarget.ProcessName("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify") == ""
            && MediaAppTarget.ProcessName("Vendor.Player_8wekyb3d8bbwe!Player.exe") == "" && MediaAppTarget.ProcessName(@"D:\Apps!\Player") == "");

        // Issue #401: sessions of QQ Music, NetEase, and KuGou merge into their direct connection even with "!" in install folders.
        string Named(string id) => MediaAppTarget.DisplayName(id, _ => null);
        string[] qq = ["QQMusic.exe", @"D:\Tencent\QQMusic\QQMusic.exe", @"D:\Apps!\QQMusic.exe", "qqmusic.exe", "QQMusic", "Tencent.QQMusic"];
        string[] netease = ["cloudmusic.exe", @"C:\Program Files\NetEase\CloudMusic\cloudmusic.exe", @"D:\Apps!\CloudMusic\cloudmusic.exe", "cloudmusic"];
        check("SessionOf merges QQ Music, NetEase, and KuGou session variants into their direct connections",
            qq.All(id => Named(id) == "QQ 音乐" && MediaAppTarget.SessionOf(id, "QQMusic"))
            && netease.All(id => Named(id) == "网易云音乐" && MediaAppTarget.SessionOf(id, "cloudmusic"))
            && Named("kugou") == "酷狗音乐" && MediaAppTarget.SessionOf("kugou", "kugou"));

        check("SessionOf keeps other players separate and ignores parent folder names",
            !MediaAppTarget.SessionOf("Chrome", "QQMusic") && !MediaAppTarget.SessionOf("MSEdge", "cloudmusic")
            && !MediaAppTarget.SessionOf("foobar2000.exe", "QQMusic") && !MediaAppTarget.SessionOf("Spotify.exe", "kugou")
            && !MediaAppTarget.SessionOf("cloudmusic.exe", "QQMusic") && !MediaAppTarget.SessionOf("QQMusic.exe", "kugou")
            && !MediaAppTarget.SessionOf("BroNekoX.QueMusic", "QQMusic")
            && MediaAppTarget.ProcessName(@"C:\Tools\NetEase\foobar2000.exe") == "foobar2000"
            && !MediaAppTarget.SessionOf(@"C:\Tools\NetEase\foobar2000.exe", "cloudmusic")
            && !MediaAppTarget.SessionOf(@"D:\Tools\QQMusic\foobar2000.exe", "QQMusic"));

        MediaAppProcess P(int pid, string name, string appId = "", string? family = null) => new(pid, name, family, appId);
        var queMusic = new MediaAppOwner(null, MediaAppTarget.ProcessName("BroNekoX.QueMusic"), "BroNekoX.QueMusic");
        var browser = new MediaAppOwner(null, "chrome", "Chrome");
        var foobar = new MediaAppOwner(null, MediaAppTarget.ProcessName("foobar2000.exe"), "foobar2000.exe");
        var spotifyStore = new MediaAppOwner(null, MediaAppTarget.ProcessName("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"), "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify");
        check("Plays matches by resolved AppId, browser/executable name, or known process siblings",
            MediaAppTarget.Plays(queMusic, P(1, "QueMusic", "BroNekoX.QueMusic")) && !MediaAppTarget.Plays(queMusic, P(2, "BroNekoX"))
            && !MediaAppTarget.Plays(queMusic, P(3, "QueMusic", "Probe.Other.Player"))
            && MediaAppTarget.Plays(browser, P(4, "chrome", "Chrome")) && MediaAppTarget.Plays(browser, P(5, "chrome")) && !MediaAppTarget.Plays(browser, P(6, "msedge", "MSEdge"))
            && MediaAppTarget.Plays(foobar, P(7, "foobar2000", @"{6D809377-6AF0-444B-8957-A3773F02200E}\foobar2000\foobar2000.exe")) && !MediaAppTarget.Plays(foobar, P(8, "foobar"))
            && MediaAppTarget.Plays(new(42, "cloudmusic", "cloudmusic.exe"), P(42, "cloudmusic"))
            && MediaAppTarget.Plays(new(42, "cloudmusic", "cloudmusic.exe"), P(43, "cloudmusic"))
            && !MediaAppTarget.Plays(new(42, "cloudmusic", "cloudmusic.exe"), P(44, "chrome")));
        check("Plays matches packaged players by package family",
            MediaAppTarget.Plays(spotifyStore, P(9, "Spotify", family: "SpotifyAB.SpotifyMusic_zpdnekdrzrea0"))
            && !MediaAppTarget.Plays(spotifyStore, P(10, "SpotifyAB")));

        IgnoredMediaApp[] ignored = [new("Chrome"), new("cloudmusic.exe"), new("kugou"), new("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify")];
        check("Ignores matches by session id, direct-connection process name, and exact custom AppId",
            MediaAppTarget.Ignores(ignored, "chrome", "chrome") && MediaAppTarget.Ignores(ignored, "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "")
            && !MediaAppTarget.Ignores(ignored, "MSEdge", "msedge") && !MediaAppTarget.Ignores(ignored, "SpotifyAB.Other_zpdnekdrzrea0!Spotify", "")
            && MediaAppTarget.Ignores(ignored, "", "cloudmusic") && MediaAppTarget.Ignores(ignored, "", "kugou")
            && !MediaAppTarget.Ignores(ignored, "", "QQMusic") && !MediaAppTarget.Ignores([], "Chrome", "chrome")
            && MediaAppTarget.Ignores([new("BroNekoX.QueMusic")], "BroNekoX.QueMusic", "") && !MediaAppTarget.Ignores([new("BroNekoX.QueMusic")], "", "BroNekoX"));

        var settings = new DeckSettings { IgnoredMediaApps = [new(" Chrome ", "Google Chrome"), new("chrome", "Again"), new(""), null!] };
        settings.Normalize();
        var copy = settings.Copy(); copy.IgnoredMediaApps.Add(new("kugou"));
        check("IgnoredMediaApps normalizes unique ids and isolates copies",
            settings.IgnoredMediaApps is [{ AppId: "Chrome", Name: "Google Chrome" }] && copy.IgnoredMediaApps.Count == 2);

        string? Listed(string id) => id == "BroNekoX.QueMusic" ? "QueMusic" : null;
        check("DisplayName resolves well-known, listed, QueMusic fallback, and executable names; PackageFamily parses packaged IDs",
            MediaAppTarget.DisplayName("cloudmusic.exe", Listed) == "网易云音乐" && MediaAppTarget.DisplayName("Chrome", Listed) == "Google Chrome"
            && MediaAppTarget.DisplayName("BroNekoX.QueMusic", Listed) == "QueMusic" && MediaAppTarget.DisplayName("BroNekoX.QueMusic", _ => null) == "QueMusic"
            && MediaAppTarget.DisplayName("foobar2000.exe", Listed) == "foobar2000" && MediaAppTarget.DisplayName("Vendor.Product.Player", Listed) == "Vendor.Product.Player"
            && new MediaAppOwner(null, "x", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify").PackageFamily == "SpotifyAB.SpotifyMusic_zpdnekdrzrea0"
            && new MediaAppOwner(null, "chrome", "Chrome").PackageFamily is null);

        MediaAppWindow W(int handle, int pid, string name, string title = "Window", bool visible = true, bool minimized = false, bool tool = false,
            bool owned = false, bool cloaked = false, string appId = "", string? family = null) =>
            new(handle, pid, name, family, appId, visible, minimized, tool, owned, cloaked, title);
        var chrome = new MediaAppOwner(null, "chrome", "Chrome");
        check("Choose picks topmost ordinary or minimized window, skips hidden/untitled/tool/owned, and returns null for tray-only",
            MediaAppTarget.Choose(chrome, [W(1, 9, "notepad"), W(2, 5, "chrome"), W(3, 6, "chrome")])?.Handle == 2
            && MediaAppTarget.Choose(chrome, [W(1, 5, "chrome", visible: false), W(2, 5, "chrome", title: ""), W(3, 5, "chrome", tool: true), W(4, 5, "chrome", owned: true), W(5, 5, "chrome")])?.Handle == 5
            && MediaAppTarget.Choose(chrome, [W(7, 5, "chrome", minimized: true)])?.Handle == 7
            && MediaAppTarget.Choose(new(null, "cloudmusic", "cloudmusic.exe"), [W(1, 4, "cloudmusic", visible: false), W(2, 9, "chrome")]) is null);
        check("Choose prefers uncloaked windows over cloaked and exact PID over process name",
            MediaAppTarget.Choose(chrome, [W(1, 5, "chrome", cloaked: true), W(2, 5, "chrome")])?.Handle == 2
            && MediaAppTarget.Choose(chrome, [W(1, 5, "chrome", cloaked: true)])?.Handle == 1
            && MediaAppTarget.Choose(new(42, "cloudmusic", "cloudmusic.exe"), [W(1, 41, "cloudmusic"), W(2, 42, "cloudmusic")])?.Handle == 2);
        var spotify = new MediaAppOwner(null, "SpotifyAB.SpotifyMusic_zpdnekdrzrea0", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify");
        check("Choose matches packaged apps by AppId or package family and custom-AppId processes",
            MediaAppTarget.Choose(spotify, [W(1, 3, "ApplicationFrameHost", appId: "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify")])?.Handle == 1
            && MediaAppTarget.Choose(spotify, [W(2, 8, "Spotify", family: "SpotifyAB.SpotifyMusic_zpdnekdrzrea0")])?.Handle == 2
            && MediaAppTarget.Choose(spotify, [W(3, 8, "Spotify")]) is null
            && MediaAppTarget.Choose(queMusic, [W(1, 3, "BroNekoX"), W(2, 4, "QueMusic", appId: "BroNekoX.QueMusic")])?.Handle == 2);
    }
}
