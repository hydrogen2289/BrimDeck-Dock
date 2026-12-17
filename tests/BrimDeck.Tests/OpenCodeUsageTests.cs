using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

static class OpenCodeUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var profile = Path.Combine(root, "opencode-profile");
        var xdg = Path.Combine(root, "opencode-xdg");
        var defaultData = Path.Combine(profile, ".local", "share", "opencode");
        check("OpenCode resolves XDG_DATA_HOME and OPENCODE_DB overrides while ignoring relative/memory values",
            OpenCodeUsage.DataFolder(profile, xdg) == Path.Combine(xdg, "opencode") && OpenCodeUsage.DataFolder(profile, "relative") == defaultData
            && OpenCodeUsage.Database(defaultData, "other.db") == Path.Combine(defaultData, "other.db")
            && OpenCodeUsage.Database(defaultData, Path.Combine(root, "x.db")) == Path.Combine(root, "x.db")
            && OpenCodeUsage.Database(defaultData, ":memory:") == Path.Combine(defaultData, "opencode.db"));

        // Credentials & UsageAddress HTTPS enforcement.
        var expires = DateTimeOffset.Parse("2026-11-25T00:00:00Z");
        var data = Path.Combine(root, "opencode-credentials"); Directory.CreateDirectory(data);
        var desktop = new Database();
        desktop.Credentials = [["""{"type":"key","key":"oc_sk_row"}"""], [OAuth("fixture-access", expires)]];
        bool oauthWins = OpenCodeUsage.ReadCredential(desktop, "db", data) is { Token: "fixture-access" };
        desktop.Credentials = null;
        File.WriteAllText(Path.Combine(data, "auth.json"), """{"anthropic":{"type":"api","key":"sk-ant"},"opencode-go":{"type":"api","key":" oc_sk_go "},"opencode":{"type":"api","key":"oc_sk_zen"}}""");
        bool authJsonFallback = OpenCodeUsage.ReadCredential(desktop, "db", data) is { Token: "oc_sk_go", Workspace: "" };
        File.WriteAllText(Path.Combine(data, "auth.json"), "{bad");
        check("OpenCode credential priority prefers OAuth over key over 1.x auth.json, redacts secrets, and enforces HTTPS UsageAddress",
            OpenCodeUsage.Parse(OAuth("fixture-access", expires)) is { Token: "fixture-access", Workspace: "org_fixture" } s && s.Expired(expires) && !s.ToString().Contains("fixture")
            && OpenCodeUsage.Parse("""{"type":"wellknown","key":"x"}""") is null && OpenCodeUsage.Parse("{bad") is null
            && oauthWins && authJsonFallback && OpenCodeUsage.ReadCredential(desktop, "db", data) is null
            && OpenCodeUsage.UsageAddress("https://console.opencode.ai")?.AbsoluteUri == "https://opencode.ai/zen/go/v1/usage"
            && OpenCodeUsage.UsageAddress("http://opencode.ai/console") is null);

        // Allowance parsing.
        using var okDoc = JsonDocument.Parse("""{"usage":{"rolling":{"status":"ok","percent":4,"resetsAt":"2026-10-26T19:30:00.000Z"},"weekly":{"status":"ok","percent":1},"monthly":{"status":"ok","percent":0}}}""");
        var quotas = OpenCodeUsage.Allowance(okDoc.RootElement, out bool limited);
        using var fullDoc = JsonDocument.Parse("""{"usage":{"rolling":{"status":"rate-limited","percent":104},"weekly":{"status":"ok"},"monthly":{"percent":-3}}}""");
        var clamped = OpenCodeUsage.Allowance(fullDoc.RootElement, out bool isLimited);
        check("OpenCode Allowance parses 5h/weekly/monthly windows, rate-limit flag, clamps [0,100], and ignores empty payloads",
            !limited && quotas.Select(q => q.Minutes).SequenceEqual(new int?[] { 300, 10080, null }) && quotas[0].ResetAt == DateTimeOffset.Parse("2026-10-26T19:30:00Z")
            && isLimited && clamped.Count == 2 && clamped[0].UsedPercent == 100 && clamped[1].UsedPercent == 0
            && OpenCodeUsage.Allowance(default, out _).Count == 0);

        // 2.x + 1.x SQLite token records.
        var start = new DateTimeOffset(new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Local));
        string At(double hours) => start.AddHours(hours).ToUnixTimeMilliseconds().ToString();
        var entries = OpenCodeUsage.Parse([
            ["m1", "s1", At(1), "glm-5.3", null, "7942", "1408", "0", "116", "20", "0.01199528"],
            ["m2", "s2", At(2), null, "claude-sonnet-4", "10", "0", "300", "5", "0", "1.5e-3"],
            ["m3", "s2", "not a time", "x", null, "1", "1", "1", "1", "1", "0"],
            ["m4", "s2", At(3), "flint-40b-free", null, "100", null, null, "7", null, "0"],
            ["m5", "s2", At(4), "grok-4.7", null, "-5", "1e30", "NaN", "2", "0", "-1"]]).ToList();
        var database = Path.Combine(root, "opencode-records.db");
        var recDb = new Database();
        var missSnap = new ProviderSnapshot(ProviderId.OpenCode); OpenCodeUsage.Read(missSnap, recDb, database, start, start.AddDays(1));
        File.WriteAllText(database, "");
        recDb.Tables = [["session_message"], ["message"]];
        recDb.Current = [["m1", "s1", At(1), "glm-5.3", null, "100", "0", "0", "10", "0", "0.001"], ["m2", "s1", At(2), "free", null, null, null, null, null, null, null]];
        recDb.Legacy = [["v1", "old", At(5), null, "kimi-k2", "50", "0", "0", "5", "0", "0.0004"]];
        var bothSnap = new ProviderSnapshot(ProviderId.OpenCode); OpenCodeUsage.Read(bothSnap, recDb, database, start, start.AddDays(2));
        recDb.Legacy = null;
        var partialSnap = new ProviderSnapshot(ProviderId.OpenCode); OpenCodeUsage.Read(partialSnap, recDb, database, start, start.AddDays(2));
        recDb.Tables = null;
        var failedSnap = new ProviderSnapshot(ProviderId.OpenCode); OpenCodeUsage.Read(failedSnap, recDb, database, start, start.AddDays(2));
        check("OpenCode parses 2.x and 1.x DB rows (reasoning as output, bounds clamping) and reports missing/partial/unreadable DBs",
            entries.Count == 4 && entries[0] is { Model: "glm-5.3", Input: 7942, CacheRead: 1408, Output: 136, ReportedCostUsd: 0.01199528m }
            && entries[1] is { Model: "claude-sonnet-4", CacheWrite: 300, ReportedCostUsd: 0.0015m }
            && entries[2].ReportedCostUsd == 0m && entries[3] is { Input: 0, CacheRead: 1_000_000_000_000_000, ReportedCostUsd: null }
            && !missSnap.UsageAvailable && bothSnap.UsageComplete && bothSnap.Entries.Select(e => e.Key).SequenceEqual(["opencode:m1", "opencode:v1"])
            && !partialSnap.UsageComplete && failedSnap.UsageAvailable && !failedSnap.UsageComplete);

        // Service integration.
        var svcXdg = Path.Combine(root, "opencode-service");
        var locations = DataLocations.Resolve(profile, root, root, null, null).WithOpenCode(profile, svcXdg, null);
        Directory.CreateDirectory(locations.OpenCodeData); File.WriteAllText(locations.OpenCodeDatabase, "");
        var now = DateTimeOffset.Parse("2026-10-26T12:00:00+08:00");
        var svcDb = new Database { Tables = [["session_message"]], Current = [["m1", "s1", now.AddHours(-1).ToUnixTimeMilliseconds().ToString(), "glm-5.3", null, "100", "0", "0", "10", "0", "0.001"]] };
        using var handler = new Handler(); using var http = new HttpClient(handler);
        using var service = new UsageService(svcDb, locations, http, () => now);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.OpenCode }] }; settings.Normalize();
        async Task<ProviderSnapshot> Refresh() => (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.OpenCode);

        var unsigned = await Refresh();
        svcDb.Credentials = [[OAuth("fixture-access", now.AddMinutes(-1))]];
        var expired = await Refresh();
        svcDb.Credentials = [[OAuth("fixture-access", now.AddDays(20))]];
        handler.Respond = _ => Reply("""{"usage":{"rolling":{"status":"ok","percent":4,"resetsAt":"2026-10-26T19:30:00.000Z"},"weekly":{"status":"ok","percent":1},"monthly":{"status":"ok","percent":0}}}""");
        var live = await Refresh();
        var call = handler.Calls.Single();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"type":"error","error":{"type":"AuthError","message":"No subscription"}}""") };
        var noGo = await Refresh();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"title":"Error 1010","cloudflare_error":true,"error_code":1010}""") };
        var cf = await Refresh();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        var rejected = await Refresh();
        svcDb.Credentials = [[OAuth("fixture-access", now.AddDays(20), server: "http://opencode.ai/console")]];
        handler.Calls.Clear(); var httpRefused = await Refresh();
        svcDb.Credentials = null;
        File.WriteAllText(Path.Combine(locations.OpenCodeData, "auth.json"), """{"opencode-go":{"type":"api","key":"oc_sk_fixture"}}""");
        handler.Calls.Clear(); handler.Respond = _ => Reply("""{"usage":{"rolling":{"percent":10},"weekly":{"percent":5},"monthly":{"percent":1}}}""");
        var keyLive = await Refresh();
        check("OpenCode service handles unsigned/expired, live OAuth+workspace+UA, 403/Cloudflare/401 errors, plain HTTP refusal, and 1.x key without workspace",
            unsigned.Entries.Count == 1 && expired.StatusLabel == Loc.T("登录已过期", "Sign-in expired")
            && call is { Uri: "https://opencode.ai/zen/go/v1/usage", Authorization: "Bearer fixture-access", Workspace: "org_fixture" } && call.UserAgent.StartsWith("BrimDeck/", StringComparison.Ordinal)
            && live.LiveQuota && live.Quotas.Count == 3 && !live.Status.Contains("fixture")
            && noGo.StatusLabel == Loc.T("未订阅 Go", "No Go plan") && cf.StatusLabel == Loc.T("暂不可用", "Unavailable") && rejected.StatusLabel == Loc.T("登录已失效", "Sign-in expired")
            && !httpRefused.LiveQuota && keyLive.LiveQuota && handler.Calls.Single() is { Authorization: "Bearer oc_sk_fixture", Workspace: null });
    }

    private static string OAuth(string access, DateTimeOffset expires, string org = "org_fixture", string server = "https://opencode.ai/console") =>
        $$$"""{"type":"oauth","access":"{{{access}}}","refresh":"fixture-refresh","expires":{{{expires.ToUnixTimeMilliseconds()}}},"metadata":{"server":"{{{server}}}","orgID":"{{{org}}}","email":"someone@example.test"}}""";
    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Database : IDesktopSources
    {
        public IReadOnlyList<string?[]>? Credentials { get; set; } = [];
        public IReadOnlyList<string?[]>? Tables { get; set; } = [];
        public IReadOnlyList<string?[]>? Current { get; set; } = [];
        public IReadOnlyList<string?[]>? Legacy { get; set; } = [];
        public IReadOnlyList<string?[]>? QueryDatabase(string database, string sql) =>
            sql.Contains("FROM credential") ? Credentials : sql.Contains("sqlite_master") ? Tables : sql.Contains("FROM session_message") ? Current : sql.Contains("FROM message ") ? Legacy : null;
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Reply("{}");
        public List<(string Uri, string? Authorization, string? Workspace, string UserAgent)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("x-opencode-org-id", out var org) ? org.Single() : null, request.Headers.UserAgent.ToString()));
            return Task.FromResult(Respond(request));
        }
    }
}
