using System.Globalization;
using System.Net;
using System.Text.Json;
using BrimDeck.Core;

static class HermesUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        check("Hermes keeps its saved identifier", ProviderCatalog.Key(ProviderId.Hermes) == "hermes" && (int)ProviderId.Hermes == 43);
        var local = Path.Combine(root, "hermes-local");
        var native = Path.Combine(local, "hermes");
        var custom = Path.Combine(root, "hermes-custom");
        var profiles = Path.Combine(custom, "profiles");
        foreach (var name in new[] { "work", "beta", "gone", ".hidden", "empty" }) Directory.CreateDirectory(Path.Combine(profiles, name));
        Directory.CreateDirectory(Path.Combine(profiles, ".deleted", "gone"));
        foreach (var path in new[] { custom, Path.Combine(profiles, "work"), Path.Combine(profiles, "beta"), Path.Combine(profiles, "gone"), Path.Combine(profiles, ".hidden") })
            File.WriteAllText(Path.Combine(path, "state.db"), "");
        var found = HermesUsage.Databases(custom);
        check("Hermes resolves HERMES_HOME (default/nested/custom) and discovers default + active profile databases only",
            HermesUsage.Root(local, "relative") == native
            && HermesUsage.Root(local, Path.Combine(native, "profiles", "work")) == native
            && HermesUsage.Root(local, Path.Combine(custom, "profiles", "work")) == custom
            && HermesUsage.Root("", null) == "" && HermesUsage.Databases("").Count == 0
            && found.Select(f => f.Profile).ToHashSet().SetEquals(["default", "beta", "work"]));

        // Row parsing: cost precedence, bounds, malformed rows, composite key isolation.
        var time = DateTimeOffset.Parse("2026-11-30T10:00:00+08:00");
        var entries = HermesUsage.Parse("default", [
            Row("s1", "deepseek-v4-flash", time, "estimated", estimated: "0.0042", input: "18298", output: "2629", cacheRead: "177152", cacheWrite: "64"),
            Row("s1", "deepseek-v4-flash", time, "actual", estimated: "0.003", actual: "0.0051"),
            Row("s1", "kimi-k3", time, "actual", estimated: "0.003", actual: "0"),
            Row("s2", "glm-5.3", time, "included", estimated: "0"),
            Row("s2", "local.gguf", time, "unknown"),
            Row("s3", "gpt-5", time, null, estimated: "0.2"),
            Row("s3", "gpt-5", time, "estimated", estimated: "-1", input: "-5", output: "1e30", cacheRead: "NaN"),
            ["s4", "gpt-5", "", "", "", "", "1", "1", "0", "0", "0", "0", "estimated", "not a time", "1"],
            ["s5", "gpt-5", "", "", "", "", "1", "1", "0", "0", "0", "0", "estimated"]]).ToList();
        check("Hermes parses tokens, cost precedence (actual > estimated > included=0 > unknown=null), bounds, and profile/route keys",
            entries.Count == 7 && entries[0] is { Model: "deepseek-v4-flash", Input: 18298, Output: 2629, CacheRead: 177152, CacheWrite: 64, ReportedCostUsd: 0.0042m }
            && entries[1].ReportedCostUsd == 0.0051m && entries[2].ReportedCostUsd == 0.003m
            && entries[3].ReportedCostUsd == 0m && entries[4].ReportedCostUsd is null && entries[5].ReportedCostUsd is null
            && entries[6] is { Input: 0, CacheRead: 0, Output: 1_000_000_000_000_000, ReportedCostUsd: null }
            && HermesUsage.Parse("work", [Row("s1", "deepseek-v4-flash", time, null)]).Single().Key != entries[0].Key
            && HermesUsage.Parse("default", [Row("s1", "deepseek-v4-flash", time, null, task: "voice_chat")]).Single().Key != entries[0].Key);

        // Multi-profile reading, partial/total unreadability, and usage-only UsageService integration.
        var start = DateTimeOffset.Parse("2026-11-01T00:00:00+08:00");
        var now = DateTimeOffset.Parse("2026-11-30T12:00:00+08:00");
        var folder = Path.Combine(root, "hermes-reading");
        var db = new Database();
        var missing = new ProviderSnapshot(ProviderId.Hermes); HermesUsage.Read(missing, db, folder, start, now);
        Directory.CreateDirectory(Path.Combine(folder, "profiles", "work"));
        string main = Path.Combine(folder, "state.db"), work = Path.Combine(folder, "profiles", "work", "state.db");
        File.WriteAllText(main, ""); File.WriteAllText(work, "");
        db.Rows[main] = [Row("s1", "deepseek-v4-flash", now.AddHours(-2), "estimated", estimated: "0.001"), Row("s2", "failed", now.AddHours(-1), "unknown", input: "0", output: "0"), Row("s3", "future", now.AddDays(2), "estimated")];
        db.Rows[work] = [Row("s1", "glm-5.3", now.AddDays(-3), "included")];
        var full = new ProviderSnapshot(ProviderId.Hermes); HermesUsage.Read(full, db, folder, start, now);
        db.Rows[work] = null;
        var partial = new ProviderSnapshot(ProviderId.Hermes); HermesUsage.Read(partial, db, folder, start, now);
        db.Rows[main] = null;
        var failed = new ProviderSnapshot(ProviderId.Hermes); HermesUsage.Read(failed, db, folder, start, now);
        check("Hermes reads all profiles excluding zero-token/future rows and marks partial or total DB read failures incomplete",
            !missing.UsageAvailable && db.QueryCount > 0
            && full.UsageAvailable && full.UsageComplete && full.Entries.Select(e => e.Model).SequenceEqual(["glm-5.3", "deepseek-v4-flash"])
            && !partial.UsageComplete && partial.Entries.Count == 1
            && failed.UsageAvailable && !failed.UsageComplete && failed.Entries.Count == 0);

        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.GlmChina, UsageSource = ProviderId.Hermes }] };
        settings.Normalize();
        db.Rows[main] = [Row("s1", "deepseek-v4-flash", now.AddHours(-1), "estimated", estimated: "0.001")];
        db.Rows[work] = [];
        using var handler = new NoNetwork(); using var http = new HttpClient(handler);
        using var service = new UsageService(db, new DataLocations("", "", "", "", "") { HermesRoot = folder }, http, () => now);
        var snap = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Hermes);
        check("Hermes operates as a local usage-only source without network calls",
            ProviderCatalog.IsUsageSource(ProviderId.Hermes) && !ProviderCatalog.Sources.Contains(ProviderId.Hermes)
            && handler.Calls == 0 && snap.UsageAvailable && snap.Entries.Single().ReportedCostUsd == 0.001m && !snap.LiveQuota);
    }

    private static string At(DateTimeOffset time) => (time.ToUnixTimeMilliseconds() / 1000.0).ToString(CultureInfo.InvariantCulture);
    private static string?[] Row(string session, string model, DateTimeOffset time, string? status, string estimated = "0", string actual = "0",
        string input = "100", string output = "10", string cacheRead = "0", string cacheWrite = "0", string task = "", string calls = "1") =>
        [session, model, "deepseek", "https://api.deepseek.com", "per_token", task, input, output, cacheRead, cacheWrite, estimated, actual, status, At(time), calls];

    private sealed class Database : IDesktopSources
    {
        public Dictionary<string, IReadOnlyList<string?[]>?> Rows { get; } = [];
        public int QueryCount;
        public IReadOnlyList<string?[]>? QueryDatabase(string database, string sql) { Interlocked.Increment(ref QueryCount); return Rows.GetValueOrDefault(database); }
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }
    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)); }
    }
}
