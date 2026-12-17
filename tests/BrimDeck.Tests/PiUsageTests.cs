using System.Net;
using System.Text.Json;
using BrimDeck.Core;

static class PiUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "pi-sessions"); Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "session.jsonl");
        var now = DateTimeOffset.Now; var time = now.AddMinutes(-1);
        string Entry(string id, string type = "message", string role = "assistant", string? date = null) => JsonSerializer.Serialize(new
        {
            type, id, timestamp = date ?? time.ToString("O"),
            message = new { role, provider = "openai-codex", model = "test-model", timestamp = time.ToUnixTimeMilliseconds(),
                usage = new { input = 10, output = 20, cacheRead = 30, cacheWrite = 40, cacheWrite1h = 15, reasoning = 7, cost = new { total = 0.12m } } }
        });
        File.WriteAllText(file, Entry("one") + "\n" + Entry("user", role: "user") + "\n");
        File.WriteAllText(Path.Combine(folder, "fork.jsonl"), Entry("one") + "\n" + Entry("two") + "\n");
        var reader = new LogReader();
        var data = reader.Read(ProviderId.Pi, folder, now);
        var first = data.Entries.First();
        File.AppendAllText(file, Entry("three"));
        bool deferred = reader.Read(ProviderId.Pi, folder, now).Entries.Count == 2;
        File.AppendAllText(file, "\n" + JsonSerializer.Serialize(new { type = "usage", id = "warm", timestamp = time.ToString("O"), kind = "future_kind", provider = "anthropic", model = "test", usage = new { input = 0, output = 0, cacheRead = 50, cost = new { total = .01m } } }) + "\n{\"usage\":broken}\n");
        var appended = reader.Read(ProviderId.Pi, folder, now);
        File.WriteAllText(file, Entry("rewritten") + "\n");
        var truncated = reader.Read(ProviderId.Pi, folder, now);
        check("Pi logs deduplicate forks, separate cache/reasoning, handle partial/standalone/malformed/truncated lines, cutoff, and missing folder",
            data.Entries.Count == 2 && first is { Total: 100, CacheWrite: 25, CacheWriteHour: 15, Output: 20, Model: "openai-codex/test-model", ReportedCostUsd: .12m }
            && deferred && appended.Entries.Count == 4 && !appended.UsageComplete
            && truncated.Entries.Count == 3
            && reader.Read(ProviderId.Pi, folder, now, now.LocalDateTime.Date.AddDays(1)).Entries.Count == 0
            && !reader.Read(ProviderId.Pi, Path.Combine(root, "no-pi"), now).UsageAvailable);

        var home = Path.Combine(root, "pi-home");
        string Sessions(string? agent = null, string? sessions = null) =>
            DataLocations.Resolve(home, root, root, null, null, piOverride: agent, piSessionOverride: sessions).PiSessions;
        bool invalidThrows = false;
        try { Sessions("bad\0agent"); } catch (ArgumentException) { invalidThrows = true; }
        check("Pi resolves default, tilde, session-over-agent, relative, file URI, invalid override throw, and Windows shell paths",
            Sessions() == Path.Combine(home, ".pi", "agent", "sessions")
            && Sessions("~/my-pi") == Path.Combine(home, "my-pi", "sessions") && Sessions("~") == Path.Combine(home, "sessions")
            && Sessions("bad\0agent", "~/my-sessions") == Path.Combine(home, "my-sessions")
            && Sessions("relative-agent") == Path.Combine(Path.GetFullPath("relative-agent"), "sessions")
            && Sessions(sessions: new Uri(Path.Combine(root, "file-url-sessions")).AbsoluteUri) == Path.Combine(root, "file-url-sessions")
            && invalidThrows
            && (!OperatingSystem.IsWindows() || Sessions(@"~\my-pi") == Path.Combine(home, "my-pi", "sessions") && new[] { "/c/my-pi", "/mnt/c/my-pi", "/cygdrive/c/my-pi" }.All(a => Sessions(a) == @"C:\my-pi\sessions")));

        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.GlmChina, UsageSource = ProviderId.Pi }] };
        settings.Normalize();
        using var handler = new NoNetwork(); using var http = new HttpClient(handler);
        using var service = new UsageService(new Desktop(), new DataLocations("", "", "", "", "") { PiSessions = folder }, http, () => now);
        var snapshot = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Pi);
        check("Pi operates as a usage-only source without network or credential access",
            ProviderCatalog.IsUsageSource(ProviderId.Pi) && !ProviderCatalog.Sources.Contains(ProviderId.Pi)
            && handler.Calls == 0 && snapshot.UsageAvailable && snapshot.Entries.Count == 3 && !snapshot.LiveQuota);
    }

    sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)); }
    }
    sealed class Desktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
    }
}
