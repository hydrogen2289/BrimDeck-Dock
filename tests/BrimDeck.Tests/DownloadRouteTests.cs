using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using BrimDeck.Core;

internal static class DownloadRouteTests
{
    private static readonly Uri Direct = new("https://github.test/releases/download/v0.2.0/BrimDeck-0.2.0-Setup.exe");
    private static readonly RouteProbe Probe = new(1000, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(1500));

    public static async Task Run(string root, Action<string, bool> check)
    {
        var file = RandomNumberGenerator.GetBytes(50_000);
        var mirrors = GitHubMirrors.For(Direct);
        var server = new RouteServer(file);
        using var http = new HttpClient(server);
        var routes = new DownloadRoutes(http, GitHubMirrors.For, Probe);

        var fastOrder = await routes.OrderAsync(Direct, file.Length, CancellationToken.None);
        check("Fast GitHub is chosen first without probing mirrors, and mirror URLs append the full GitHub URI",
            mirrors.Count == 4 && mirrors[0].AbsoluteUri == "https://v4.gh-proxy.org/" + Direct.AbsoluteUri
            && fastOrder[0] == Direct && fastOrder.Count == 5 && server.Hosts.All(host => host == "github.test"));

        server.Reset(); server.Delays["github.test"] = 600; server.Delays["v4.gh-proxy.org"] = 400; server.Delays["v6.gh-proxy.org"] = 250;
        server.Delays["axisnow.gh-proxy.org"] = 100;
        var slowOrder = await routes.OrderAsync(Direct, file.Length, CancellationToken.None);
        check("Slow GitHub probes all mirrors concurrently and orders fastest first",
            slowOrder.Select(uri => uri.Host).SequenceEqual(["cdn.gh-proxy.org", "axisnow.gh-proxy.org", "v6.gh-proxy.org", "v4.gh-proxy.org", "github.test"])
            && server.Hosts.Count(host => host != "github.test") == 4);

        server.Reset(); server.Failing.Add("github.test"); server.Failing.Add("cdn.gh-proxy.org"); server.WrongSize.Add("v4.gh-proxy.org");
        var failedOrder = await routes.OrderAsync(Direct, file.Length, CancellationToken.None);
        server.Reset(); server.Delays["github.test"] = 5000;
        var timedOutOrder = await routes.OrderAsync(Direct, file.Length, CancellationToken.None);
        check("Failed, wrong-size and timed-out addresses are placed last",
            failedOrder.Select(uri => uri.Host).Take(2).Order().SequenceEqual(["axisnow.gh-proxy.org", "v6.gh-proxy.org"])
            && failedOrder.Select(uri => uri.Host).Skip(2).SequenceEqual(["github.test", "v4.gh-proxy.org", "cdn.gh-proxy.org"])
            && timedOutOrder[^1] == Direct && timedOutOrder.Count == 5);

        // Corrupt mirror failover and all-corrupt cleanup.
        var manifest = new UpdateManifest("0.2.0", "notes", "BrimDeck-0.2.0-Setup.exe", file.Length, Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant());
        server.Reset(); server.Manifest = manifest.ToJson(); server.Delays["github.test"] = 600; server.Corrupt.Add("cdn.gh-proxy.org");
        server.Delays["axisnow.gh-proxy.org"] = 100; server.Delays["v6.gh-proxy.org"] = 250; server.Delays["v4.gh-proxy.org"] = 400;
        var directory = Path.Combine(root, "download-routes");
        var backend = new InstallerUpdateBackend(http, new Uri("https://github.test/latest/update.json"), (_, _) => Direct, "0.1.0", directory,
            UpdateMode.Installer, _ => true, routes: routes);
        var release = await backend.CheckAsync(CancellationToken.None);
        server.Downloads.Clear();
        await backend.DownloadAsync(release!, _ => { }, CancellationToken.None);
        check("A damaged download from one mirror is discarded and the next mirror succeeds",
            server.Downloads.SequenceEqual(["cdn.gh-proxy.org", "axisnow.gh-proxy.org"]) && backend.PendingRelease == release
            && File.ReadAllBytes(Path.Combine(directory, manifest.File)).SequenceEqual(file));

        server.Reset(); server.Delays["github.test"] = 600;
        foreach (var host in GitHubMirrors.Hosts.Append("github.test")) server.Corrupt.Add(host);
        backend = new InstallerUpdateBackend(http, new Uri("https://github.test/latest/update.json"), (_, _) => Direct, "0.1.0", Path.Combine(root, "download-routes-bad"),
            UpdateMode.Installer, _ => true, routes: routes);
        release = await backend.CheckAsync(CancellationToken.None);
        server.Downloads.Clear(); bool rejected = false;
        try { await backend.DownloadAsync(release!, _ => { }, CancellationToken.None); } catch (InvalidDataException) { rejected = true; }
        check("When every address fails checksum, InvalidDataException is thrown and partial files are cleaned up",
            rejected && server.Downloads.Count == 5 && backend.PendingRelease is null && !File.Exists(Path.Combine(root, "download-routes-bad", manifest.File + ".partial")));

        // Mid-download handover resume, corrupt-prefix full retry, and cancellation stopping failover.
        server.Reset(); server.Manifest = manifest.ToJson(); server.Cuts["github.test"] = new([20_000, 0]);
        directory = Path.Combine(root, "download-routes-resume");
        backend = new InstallerUpdateBackend(http, new Uri("https://github.test/latest/update.json"), (_, _) => Direct, "0.1.0", directory,
            UpdateMode.Installer, _ => true, routes: routes) { ResumeWait = TimeSpan.Zero };
        release = await backend.CheckAsync(CancellationToken.None);
        server.Starts.Clear();
        await backend.DownloadAsync(release!, _ => { }, CancellationToken.None);
        check("A stalled address hands over and the next mirror resumes from received bytes",
            server.Starts.SequenceEqual([("github.test", 0L), ("github.test", 20_000L), ("v4.gh-proxy.org", 20_000L)])
            && File.ReadAllBytes(Path.Combine(directory, manifest.File)).SequenceEqual(file));

        server.Reset(); server.Corrupt.Add("github.test"); server.Cuts["github.test"] = new([20_000, 0]);
        await backend.DownloadAsync(release!, _ => { }, CancellationToken.None);
        check("A mirror that resumed a corrupt prefix retries the full package from byte 0",
            server.Starts.SequenceEqual([("github.test", 0L), ("github.test", 20_000L), ("v4.gh-proxy.org", 20_000L), ("v4.gh-proxy.org", 0L)])
            && File.ReadAllBytes(Path.Combine(directory, manifest.File)).SequenceEqual(file));

        server.Reset();
        using var cancel = new CancellationTokenSource();
        server.OnDownload = cancel.Cancel;
        server.Downloads.Clear(); bool cancelled = false;
        try { await backend.DownloadAsync(release!, _ => { }, cancel.Token); } catch (OperationCanceledException) { cancelled = true; }
        check("A cancelled download stops immediately without failing over", cancelled && server.Downloads.Count == 1);
    }

    private sealed class RouteServer(byte[] file) : HttpMessageHandler
    {
        public Dictionary<string, int> Delays { get; } = [];
        public HashSet<string> Failing { get; } = [];
        public HashSet<string> WrongSize { get; } = [];
        public HashSet<string> Corrupt { get; } = [];
        public List<string> Hosts { get; } = [];
        public List<string> Downloads { get; } = [];
        public Dictionary<string, Queue<int>> Cuts { get; } = [];
        public List<(string Host, long From)> Starts { get; } = [];
        public string Manifest { get; set; } = "";
        public Action? OnDownload { get; set; }

        public void Reset()
        {
            Delays.Clear(); Failing.Clear(); WrongSize.Clear(); Corrupt.Clear(); Downloads.Clear(); Cuts.Clear(); Starts.Clear(); OnDownload = null;
            lock (Hosts) Hosts.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/update.json")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest) };
            var host = uri.Host;
            lock (Hosts) Hosts.Add(host);
            if (Delays.TryGetValue(host, out var delay)) await Task.Delay(delay, cancellationToken);
            if (Failing.Contains(host)) throw new HttpRequestException("unreachable");
            if (host != "github.test" && uri.PathAndQuery.TrimStart('/') != Direct.AbsoluteUri) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = Corrupt.Contains(host) ? [(byte)(file[0] ^ 0xFF), .. file.AsSpan(1)] : file;
            var total = WrongSize.Contains(host) ? file.Length + 1 : file.Length;
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (range?.To is { } last)
            {
                var end = (int)Math.Min(last, body.Length - 1);
                var content = new ByteArrayContent(body, 0, end + 1);
                content.Headers.ContentRange = new ContentRangeHeaderValue(0, end, total);
                return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
            }
            long from = range?.From ?? 0;
            Downloads.Add(host); Starts.Add((host, from));
            OnDownload?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            int? limit = Cuts.TryGetValue(host, out var cuts) && cuts.TryDequeue(out var cut) ? cut : null;
            var download = new StreamContent(new InstallerUpdateTests.BreakingStream(body, from, limit));
            download.Headers.ContentLength = body.Length - from;
            if (from == 0) return new HttpResponseMessage(HttpStatusCode.OK) { Content = download };
            download.Headers.ContentRange = new ContentRangeHeaderValue(from, body.Length - 1, total);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = download };
        }
    }
}
