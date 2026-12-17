using System.Diagnostics;
using System.Net;
using System.Text.Json;
using BrimDeck.Core;

// Launch responsiveness: progressive publish, deadline cutoff preserving local stats, background pricing, fresh price cache, and parallel org reads.
static class UsageStartupTests
{
    sealed class Gate : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            await Release.Task.WaitAsync(cancellation);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    sealed class Desktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
        public string? UnprotectUserData(string base64)
        { var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64)); return text.StartsWith("sealed:") ? text[7..] : null; }
    }

    sealed class Replies(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        { Interlocked.Increment(ref Calls); return Task.FromResult(answer(request.RequestUri!)); }
    }

    public static async Task Run(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "usage-startup"); Directory.CreateDirectory(folder);
        var pi = Path.Combine(folder, "pi"); Directory.CreateDirectory(pi);
        var home = Path.Combine(folder, "codeagent");
        var project = Path.Combine(home, "projects", "D--work"); Directory.CreateDirectory(project);
        var now = DateTimeOffset.Now;
        File.WriteAllText(Path.Combine(project, "session-1.jsonl"), JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = now.AddMinutes(-1).ToString("O"), _cac_modelId = "maas-test",
            message = new { id = "msg_1", type = "message", role = "assistant", model = "maas-test", usage = new { input_tokens = 100, cache_read_input_tokens = 0, cache_creation_input_tokens = 0, output_tokens = 20 } }
        }) + "\n");
        File.WriteAllText(CodeAgentUsage.CredentialFile(home), JsonSerializer.Serialize(new
        { idaasOAuth = new { xAuthToken = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("sealed:secret-token")), xAuthExpires = now.AddDays(2).ToUnixTimeMilliseconds(), mtoken = "x" } }));
        var locations = new DataLocations("", "", "", "", "") { CodeAgentHome = home, PiSessions = pi };
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.CodeAgent, UsageSource = ProviderId.Pi }] };
        settings.Normalize();

        // First round publishes fast source before slow one finishes, returns whole result, and only first round publishes progressively.
        using (var gate = new Gate())
        {
            using var http = new HttpClient(gate);
            using var service = new UsageService(new Desktop(), locations, http, () => now);
            var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int progressCalls = 0;
            var round = service.RefreshAsync(settings, default, null, list =>
            {
                Interlocked.Increment(ref progressCalls);
                if (list.Any(s => s.Id == ProviderId.Pi)) first.TrySetResult(list.All(s => s.Id != ProviderId.CodeAgent));
            });
            bool publishedEarly;
            try { publishedEarly = await first.Task.WaitAsync(TimeSpan.FromSeconds(10)) && !round.IsCompleted; }
            finally { gate.Release.TrySetResult(); }
            var result = await round;
            int afterFirst = progressCalls;
            await service.RefreshAsync(settings, default, null, _ => Interlocked.Increment(ref progressCalls));
            check("First round publishes fast source progressively, returns all sources whole, and later rounds skip progressive callback",
                publishedEarly && result.Select(s => s.Id).Order().SequenceEqual(new[] { ProviderId.Pi, ProviderId.CodeAgent }.Order())
                && result.Single(s => s.Id == ProviderId.CodeAgent).Entries.Count == 1 && afterFirst >= 1 && progressCalls == afterFirst);
        }

        // Deadline cuts off stalled built-in & custom sources while preserving local stats; lifetime cancellation propagates.
        using (var gate = new Gate())
        {
            using var http = new HttpClient(gate);
            using var service = new UsageService(new Desktop(), locations, http, () => now) { Deadline = TimeSpan.FromMilliseconds(400) };
            var custom = new AppEntry { QuotaSource = ProviderId.Custom, Script = """async function fetchUsage(ctx) { await ctx.http.get("https://example.test/usage"); return [{ title: "x", percent: 1 }]; }""" };
            custom.Normalize();
            var mixed = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.CodeAgent, UsageSource = ProviderId.Pi }, custom] };
            mixed.Normalize();
            var timer = Stopwatch.StartNew();
            var result = await service.RefreshAsync(mixed);
            var stalled = result.Single(s => s.Id == ProviderId.CodeAgent);
            var customStalled = result.FirstOrDefault(s => s.Id == ProviderId.Custom);
            check("Deadline cuts off stalled built-in and custom sources while preserving local stats and finished sources",
                timer.Elapsed < TimeSpan.FromSeconds(8) && gate.Calls >= 1
                && stalled.UsageAvailable && stalled.Entries.Sum(e => e.Total) == 120 && stalled.StatusLabel == Loc.T("读取超时", "Timed out") && !stalled.LiveQuota
                && customStalled is not null && customStalled.StatusLabel == Loc.T("读取超时", "Timed out") && customStalled.Configurations.Contains(custom.ConfigurationKey)
                && result.Single(s => s.Id == ProviderId.Pi).UsageAvailable);
        }
        using (var gate = new Gate())
        {
            using var http = new HttpClient(gate);
            using var service = new UsageService(new Desktop(), locations, http, () => now);
            using var lifetime = new CancellationTokenSource(300);
            bool cancelled = false;
            try { await service.RefreshAsync(settings, lifetime.Token); } catch (OperationCanceledException) { cancelled = true; }
            check("Lifetime cancellation propagates OperationCanceledException instead of timeout snapshot", cancelled);
        }

        // Slow provider trace log omits fast sources and secrets.
        using (var gate = new Gate())
        {
            var lines = new List<string>();
            var listener = new Listener(lines);
            Trace.Listeners.Add(listener);
            try
            {
                using var http = new HttpClient(gate);
                using var service = new UsageService(new Desktop(), locations, http, () => now) { SlowProviderLog = TimeSpan.FromMilliseconds(200) };
                var round = service.RefreshAsync(settings);
                await Task.Delay(400); gate.Release.SetResult(); await round;
            }
            finally { Trace.Listeners.Remove(listener); }
            lock (lines)
                check("Slow provider trace logs provider name and ms without fast sources or secrets",
                    lines.Count(l => l.StartsWith("BrimDeck usage: CodeAgent took ", StringComparison.Ordinal) && l.EndsWith(" ms", StringComparison.Ordinal)) == 1
                    && !lines.Any(l => l.Contains("Pi took", StringComparison.Ordinal)) && !lines.Any(l => l.Contains("secret", StringComparison.Ordinal)));
        }

        // BackgroundPrices: non-blocking, deduplicated, silent on unchanged/cancelled/failed.
        {
            int starts = 0, landed = 0, quietLanded = 0;
            var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var prices = new BackgroundPrices(async ct => { Interlocked.Increment(ref starts); await hang.Task.WaitAsync(ct); return true; }, () => Interlocked.Increment(ref landed));
            var timer = Stopwatch.StartNew();
            prices.Start(default); prices.Start(default);
            bool quick = timer.Elapsed < TimeSpan.FromMilliseconds(500);
            using var gate = new Gate(); gate.Release.SetResult();
            using var http = new HttpClient(gate);
            using var service = new UsageService(new Desktop(), locations, http, () => now);
            var result = await service.RefreshAsync(settings);
            for (var spin = Stopwatch.StartNew(); starts == 0 && spin.Elapsed < TimeSpan.FromSeconds(5);) await Task.Delay(5);
            await Task.Delay(50);
            bool nonBlockingAndDeduped = quick && result.Count == 2 && !prices.Running!.IsCompleted && landed == 0 && starts == 1;
            hang.SetResult(); await prices.Running!;
            prices.Start(default); await prices.Running!;
            var quiet = new BackgroundPrices(_ => Task.FromResult(false), () => quietLanded++);
            quiet.Start(default); await quiet.Running!;
            using var stop = new CancellationTokenSource();
            var stopped = new BackgroundPrices(async ct => { await Task.Delay(Timeout.Infinite, ct); return true; }, () => quietLanded++);
            stopped.Start(stop.Token); stop.Cancel(); await stopped.Running!;
            var failing = new BackgroundPrices(Task<bool> (_) => throw new InvalidOperationException("boom"), () => quietLanded++);
            failing.Start(default); await failing.Running!;
            check("BackgroundPrices is non-blocking, deduplicates active refreshes, and stays silent on unchanged/cancelled/failed runs",
                nonBlockingAndDeduped && starts == 2 && landed == 2 && quietLanded == 0);
        }

        // Price cache startup: fresh skips HTTP, stale refreshes, null official entry & unstamped legacy catalog handled.
        {
            var cache = Path.Combine(folder, "prices"); Directory.CreateDirectory(cache);
            static string Price(int n) => $$"""{"prompt":"{{n * 1e-6m}}","completion":"{{n * 5e-6m}}","input_cache_read":"{{n * 1e-7m}}"}""";
            var catalog = "{\"data\":[" + string.Join(",", new[] { "acme/model-a", "acme/model-b" }.Select(id => $$"""{"id":"{{id}}","pricing":{{Price(1)}}}""")) + "]}";
            var endpoints = "{\"data\":{\"endpoints\":[{\"provider_name\":\"x\",\"tag\":\"moonshotai\",\"pricing\":" + Price(7) + "}]}}";
            var server = new Replies(uri => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(uri.AbsolutePath == "/api/v1/models" ? catalog : endpoints) });
            var at = DateTimeOffset.Parse("2026-11-10T08:00:00Z");
            using (var http = new HttpClient(server)) using (var pricing = new Pricing(cache, http, () => at)) await pricing.RefreshAsync();
            bool coldFetched = server.Calls == 1 + Pricing.OfficialModels.Count && File.Exists(Path.Combine(cache, Pricing.OfficialFile));
            server.Calls = 0;
            bool freshSkipped;
            using (var http = new HttpClient(server)) using (var pricing = new Pricing(cache, http, () => at.AddHours(3))) { await pricing.RefreshAsync(); freshSkipped = server.Calls == 0 && pricing.ModelCount > 0; }
            using (var http = new HttpClient(server)) using (var pricing = new Pricing(cache, http, () => at.AddDays(2))) await pricing.RefreshAsync();
            bool staleRefreshed = server.Calls == 1 + Pricing.OfficialModels.Count;
            var officialPath = Path.Combine(cache, Pricing.OfficialFile);
            File.WriteAllText(officialPath, File.ReadAllText(officialPath).Replace("\"models\":[", "\"models\":[null,", StringComparison.Ordinal));
            server.Calls = 0;
            bool nullEntryIgnored;
            using (var http = new HttpClient(server)) using (var pricing = new Pricing(cache, http, () => at.AddDays(2).AddHours(1))) { await pricing.RefreshAsync(); nullEntryIgnored = pricing.ModelCount > 0 && server.Calls == 0; }
            var catalogFile = Path.Combine(cache, "model-prices.json");
            File.WriteAllText(catalogFile, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(catalogFile), "\"stamp\":\"[^\"]*\",?", ""));
            File.SetLastWriteTimeUtc(catalogFile, DateTime.UtcNow);
            server.Calls = 0;
            bool legacyRefetched;
            using (var http = new HttpClient(server)) using (var pricing = new Pricing(cache, http, () => DateTimeOffset.UtcNow)) { bool loaded = pricing.ModelCount > 0; await pricing.RefreshAsync(); legacyRefetched = loaded && server.Calls >= 1; }
            File.WriteAllText(officialPath, JsonSerializer.Serialize(new { updatedAt = DateTimeOffset.UtcNow, models = Array.Empty<ModelPrice>() }));
            server.Calls = 0;
            using (var http = new HttpClient(server)) using (var pricing = new Pricing(cache, http, () => DateTimeOffset.UtcNow)) await pricing.RefreshAsync();
            check("Price cache startup skips fresh cache, refreshes stale/unstamped/missing official entries, and tolerates null entries",
                coldFetched && freshSkipped && staleRefreshed && nullEntryIgnored && legacyRefetched && server.Calls == Pricing.OfficialModels.Count);
        }

        // SnapshotPublisher burst throttle and dispose behavior.
        {
            var seen = new List<int>();
            int immediate;
            using (var publisher = new SnapshotPublisher(list => { lock (seen) seen.Add(list.Count); }, TimeSpan.FromMilliseconds(150)))
            {
                for (int i = 1; i <= 6; i++) publisher.Publish(Enumerable.Range(0, i).Select(_ => new ProviderSnapshot(ProviderId.Pi)).ToList());
                lock (seen) immediate = seen.Count;
                await Task.Delay(400);
            }
            var late = new List<int>();
            var held = new SnapshotPublisher(list => { lock (late) late.Add(list.Count); }, TimeSpan.FromMilliseconds(150));
            held.Publish([new ProviderSnapshot(ProviderId.Pi)]); held.Publish([new ProviderSnapshot(ProviderId.Pi), new ProviderSnapshot(ProviderId.Codex)]);
            held.Dispose(); await Task.Delay(350);
            lock (seen) lock (late)
                check("SnapshotPublisher sends bursts at start and end with latest list and drops pending items on Dispose",
                    immediate == 1 && seen.SequenceEqual([1, 6]) && late.SequenceEqual([1]));
        }

        // Parallel secondary Claude organizations.
        {
            var claude = Path.Combine(folder, "claude"); Directory.CreateDirectory(claude);
            var desktop = new ClaudeFixtureSources
            {
                State = new(true, [new ClaudeCredential("token-a", "pro", ClaudeSignIn.Desktop, "acct", "org-a"), new ClaudeCredential("token-b", "team", ClaudeSignIn.Desktop, "acct", "org-b"),
                    new ClaudeCredential("token-c", "team", ClaudeSignIn.Desktop, "acct", "org-c")])
            };
            var delay = TimeSpan.FromMilliseconds(600);
            var started = new List<DateTimeOffset>();
            string Body(int used) => JsonSerializer.Serialize(new { five_hour = new { utilization = used, resets_at = now.AddHours(4) }, seven_day = new { utilization = used + 20, resets_at = now.AddDays(5) } });
            var server = new Delayed(request => { if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/usage", StringComparison.Ordinal)) { lock (started) started.Add(DateTimeOffset.UtcNow); return delay; } return TimeSpan.Zero; },
                request => request.RequestUri!.AbsolutePath.EndsWith("/oauth/usage", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body(10)) } : new HttpResponseMessage(HttpStatusCode.NotFound));
            using var http = new HttpClient(server);
            using var service = new UsageService(desktop, new DataLocations(claude, "", "", "", ""), http, () => now);
            var timer = Stopwatch.StartNew();
            var snapshot = (await service.RefreshAsync(new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Claude }] })).Single();
            check("Secondary Claude organizations fetch in parallel and merge all quotas",
                started.Count == 3 && timer.Elapsed < delay * 2.7 && timer.Elapsed >= delay * 1.8 && snapshot.LiveQuota && snapshot.Quotas.Count == 6);
        }
    }

    sealed class Delayed(Func<HttpRequestMessage, TimeSpan> delay, Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        { var wait = delay(request); if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellation); return answer(request); }
    }

    sealed class Listener(List<string> lines) : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { if (message is not null) lock (lines) lines.Add(message); }
    }
}
