using System.Net;
using System.Text.Json;
using BrimDeck.Core;

// Xiaomi MiMo desktop subscription, SQLite token records, linked auth.json keys, and manual API/Token Plan keys (absorbs MiMoApiTests).
static class MiMoUsageTests
{
    private const string Member = """
        {"code":0,"data":{"groupCode":null,"current":{"id":1,"planCode":"mimo-cn-basic","title":"MiMo 入门","planTier":1,"status":"ACTIVE",
         "renewalMode":"MONTHLY","source":"ORDER_SUB","startTime":"2026-11-13T20:00:00","endTime":"2026-12-13T20:00:00","percent":78.5,
         "nextResetTime":"2026-11-20T00:00:00"},"subscriptions":[]}}
        """;
    private const string BalanceJson = """{"object":"balance","is_available":true,"balance_infos":[{"currency":"CNY","cash_balance":"1.00","gift_balance":"4.99","frozen_balance":"0.00","credit_limit":"0.00","credit_available":"0.00","total_available":"5.99"}]}""";
    private const string DailyJson = """{"object":"list","data":[{"date":"2026-11-13","resource_type":"model","name":"mimo-v2.6-flash","currency":"CNY","consumed_amount":"0.009298","total_tokens":25241,"request_count":2},{"date":"2026-11-12","name":"mimo-v2.6-pro","currency":"CNY","consumed_amount":"0.5"}]}""";
    private const string PlanJson = """{"object":"token_plan","plan_code":"lite","period":{"start_at":"2026-11-13 12:36:00","end_at":"2026-12-13 23:59:59"},"quota":{"total_credits":4100000000,"used_credits":410000000,"remaining_credits":3690000000},"auto_renew":true,"claw_enabled":false}""";
    private static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }

    public static async Task Run(string root, Action<string, bool> check)
    {
        // SQLite token records & XDG override.
        var profile = Path.Combine(root, "mimo-user"); var xdg = Path.Combine(root, "xdg");
        string?[] Row(string id, string provider, string model, string input, string read, string output, string reasoning, string cost) =>
            [id, "ses_1", "1794571395524", provider, model, input, read, "0", output, reasoning, cost];
        var entries = MiMoUsage.Parse([
            Row("msg_1", "mimo-desktop", "mimo-v2.6-pro", "6238", "35712", "18", "19", "0"),
            Row("msg_2", "xiaomi", "mimo-v2.6-flash", "8582", "16384", "10", "41", "0.0012616352"),
            Row("msg_3", "xiaomi", "mimo-v2.6-flash", "x", "", "", "", ""), ["bad"]]).ToList();
        var database = Path.Combine(root, "mimo-records", "mimocode.db"); Directory.CreateDirectory(Path.GetDirectoryName(database)!);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1794573000000);
        var miss = new ProviderSnapshot(ProviderId.MiMo); MiMoUsage.Read(miss, new Desktop(null), database, now.AddDays(-1), now);
        File.WriteAllText(database, "");
        var desk = new Desktop(null) { Rows = [Row("msg_1", "mimo-desktop", "mimo-v2.6-pro", "6238", "35712", "18", "19", "0")] };
        var found = new ProviderSnapshot(ProviderId.MiMo); MiMoUsage.Read(found, desk, database, now.AddDays(-1), now);
        check("MiMo parses SQLite token records (reasoning as output, desktop 0 cost left unpriced), respects XDG_DATA_HOME, and marks missing DB unavailable",
            DataLocations.Resolve(profile, root, root, null, null).WithOpenCode(profile, xdg, null).MiMoDatabase == Path.Combine(xdg, "mimocode", "mimocode.db")
            && entries.Count == 3 && entries[0] is { Model: "mimo-v2.6-pro", Input: 6238, CacheRead: 35712, Output: 37, ReportedCostUsd: null }
            && entries[1].ReportedCostUsd == 0.0012616352m && entries[2] is { Total: 0, ReportedCostUsd: null }
            && !miss.UsageAvailable && found.UsageAvailable && found.Entries.Count == 1);

        // Desktop membership parsing, cookies/session, renewal, and service.
        var member = MiMoUsage.ParseSubscription(Json(Member));
        var utc = MiMoUsage.ParseSubscription(Json(Member.Replace("2026-11-20T00:00:00", "2026-11-19T16:00:00Z")));
        bool badSubThrows; try { MiMoUsage.ParseSubscription(Json("""{"code":500,"data":null}""")); badSubThrows = false; } catch (InvalidDataException) { badSubThrows = true; }
        (string, string, string)[] cookies = [("serviceToken", "st", "mimo-server-cn.xiaomimimo.com"), ("serviceToken", "old", ".xiaomimimo.com"),
            ("mimopc_ph", "ph", ".xiaomimimo.com"), ("other", "o", "example.com"), ("passToken", "pt", "account.xiaomi.com"), ("userId", "1", ".xiaomi.com"),
            ("deviceId", "pc_1", ".xiaomi.com"), ("bad name", "x", "mimo-server-cn.xiaomimimo.com")];
        var session = MiMoUsage.Session(cookies);
        check("MiMo parses desktop subscription (CST/UTC resets, empty/error) and filters, merges, and redacts session cookies",
            member.Plan == Loc.T("入门", "Starter") && member.Weekly is { Minutes: 10080 } w && Math.Abs(w.UsedPercent - 21.5) < 1e-9
            && w.ResetAt == new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.FromHours(8))
            && utc.Weekly?.ResetAt == new DateTimeOffset(2026, 11, 19, 16, 0, 0, TimeSpan.Zero)
            && MiMoUsage.ParseSubscription(Json("""{"code":0,"data":{"current":null,"subscriptions":[]}}""")) is { Plan: "", Weekly: null } && badSubThrows
            && session.Cookie == "serviceToken=st; mimopc_ph=ph" && session.Account == "passToken=pt; userId=1; deviceId=pc_1"
            && MiMoUsage.MiMoSession.Parse(session.Serialize()) == session && MiMoUsage.MiMoSession.Parse("{bad") is null
            && session.ToString() == nameof(MiMoUsage.MiMoSession)
            && MiMoUsage.CookieValue("a=1; passToken=x=y", "passToken") == "x=y"
            && MiMoUsage.Merge("serviceToken=st; a=1; b=2", ["serviceToken=new; Path=/", "c=3; Domain=.xiaomimimo.com", "a=; Max-Age=0", "b=2; Expires=Thu, 01 Jan 1970 00:00:00 GMT"]) == "serviceToken=new; c=3");

        var flowSession = new MiMoUsage.MiMoSession("serviceToken=old; mimopc_ph=ph", "passToken=pt; userId=1; deviceId=pc_1", "Chrome/142");
        var flow = new Flow(signedIn: true);
        var renewed = await MiMoUsage.RenewAsync(flowSession, flow, CancellationToken.None);
        var failedRenew = await MiMoUsage.RenewAsync(flowSession, new Flow(signedIn: false), CancellationToken.None);
        var noPassRenew = await MiMoUsage.RenewAsync(flowSession with { Account = "userId=1" }, new Flow(true), CancellationToken.None);
        check("MiMo session renewal follows account.xiaomi.com -> /api/sts and updates cookies, returning null when logged out or missing passToken",
            flow.Requests.Select(r => r.Path).SequenceEqual(["/api/user/xiaomi/me", "/pass/serviceLogin", "/api/sts"])
            && renewed is { Cookie: "serviceToken=new; mimopc_ph=ph", Account: "passToken=pt2; userId=1; deviceId=pc_1" }
            && failedRenew is null && noPassRenew is null);

        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.MiMo, UsageSource = ProviderId.MiMo }] }; settings.Normalize();
        async Task<(ProviderSnapshot Snapshot, DesktopApi Handler)> RefreshDesktop(string? sess, HttpStatusCode status, string body)
        {
            var h = new DesktopApi(status, body);
            using var http = new HttpClient(h);
            using var svc = new UsageService(new Desktop(sess), new DataLocations("", "", "", "", "") { MiMoDatabase = Path.Combine(root, "mimo-none", "mimocode.db") }, http, () => now);
            return ((await svc.RefreshAsync(settings)).Single(s => s.Id == ProviderId.MiMo), h);
        }
        var signedIn = new MiMoUsage.MiMoSession("serviceToken=st", "").Serialize();
        var (dUnsigned, h0) = await RefreshDesktop(null, HttpStatusCode.OK, Member);
        var (dLive, h1) = await RefreshDesktop(signedIn, HttpStatusCode.OK, Member);
        var (dNone, _) = await RefreshDesktop(signedIn, HttpStatusCode.OK, """{"code":0,"data":{"current":null,"subscriptions":[]}}""");
        var (d401, _) = await RefreshDesktop(signedIn, HttpStatusCode.Unauthorized, """{"error":"x","code":401}""");
        check("MiMo desktop service skips HTTP when unsigned, reads live membership, and reports no membership or 401 expiry",
            h0.Cookies.Count == 0 && !dUnsigned.LiveQuota
            && h1.Cookies.SequenceEqual(["serviceToken=st"]) && dLive is { LiveQuota: true, Quotas.Count: 1 }
            && dNone.StatusLabel == Loc.T("未订阅会员", "No membership") && d401.StatusLabel == Loc.T("登录已失效", "Sign-in expired"));

        await ApiAndLinked(root, check);
    }

    // Merged from MiMoApiTests: Open Platform balance/Token Plan APIs and linked auth.json credentials.
    private static async Task ApiAndLinked(string root, Action<string, bool> check)
    {
        check("MiMo sources keep their saved identifiers, and linked keys use the MiMo statistics source",
            ProviderCatalog.Key(ProviderId.MiMoApi) == "mimo-api" && (int)ProviderId.MiMoApi == 27
            && ProviderCatalog.Key(ProviderId.MiMoTokenPlan) == "mimo-token-plan" && (int)ProviderId.MiMoTokenPlan == 28
            && ProviderCatalog.Key(ProviderId.MiMoLinked) == "mimo-linked" && (int)ProviderId.MiMoLinked == 29
            && new AppEntry { QuotaSource = ProviderId.MiMoLinked }.UsageSource == ProviderId.MiMo);
        var now = new DateTimeOffset(2026, 11, 13, 21, 0, 0, TimeSpan.FromHours(8));
        var balance = MiMoUsage.Balance(Json(BalanceJson), out bool available);
        var month = MiMoUsage.MonthSpend(Json(DailyJson), "CNY", now);
        var (planName, plan) = MiMoUsage.TokenPlan(Json(PlanJson))!.Value;
        check("MiMo Open Platform parses balance, UTC-reset monthly spend, and Token Plan credits",
            available && balance.Select(m => (m.Id, m.Amount)).ToHashSet().SetEquals([("total", 5.99m), ("cash", 1.00m), ("gift", 4.99m)])
            && month is { Kind: MetricKind.Spend, Amount: 0.509298m } && month.ResetAt == new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
            && planName == "Lite" && plan is { Kind: MetricKind.Count, Total: 4100000000m, Used: 410000000m }
            && plan.ResetAt == new DateTimeOffset(2026, 12, 13, 23, 59, 59, TimeSpan.Zero)
            && MiMoUsage.TokenPlan(Json("""{"plan_code":null}""")) is null);

        var entry = new AppEntry { QuotaSource = ProviderId.MiMoApi, SecretRevision = Guid.NewGuid() };
        var secrets = new Secrets(); secrets.Write(entry.InstanceId, "sk-typed");
        var handler = new PlatformApi(); using var http = new HttpClient(handler);
        using var providers = new ConfiguredProviders(secrets, http, () => now);
        var apiOk = (await providers.TestAsync(entry)).Snapshot;
        check("A pay-as-you-go key goes to api.xiaomimimo.com only and asks for this month's daily charges",
            handler.Hosts.Count > 0 && handler.Hosts.All(host => host == "api.xiaomimimo.com")
            && handler.Paths.Contains("/v1/platform/usage/daily?start_date=2026-11-01&end_date=2026-11-13"));
        handler.Hosts.Clear(); secrets.Write(entry.InstanceId, "tp-typed");
        var wrongAsApi = (await providers.TestAsync(entry)).Snapshot;
        bool tpBlockedOnApi = !wrongAsApi.LiveQuota && handler.Hosts.Count == 0 && wrongAsApi.Status.Contains("Token Plan");
        var tpEntry = new AppEntry { QuotaSource = ProviderId.MiMoTokenPlan, SecretRevision = Guid.NewGuid() };
        secrets.Write(tpEntry.InstanceId, "tp-typed");
        var tpOk = (await providers.TestAsync(tpEntry)).Snapshot;
        handler.Hosts.Clear(); secrets.Write(tpEntry.InstanceId, "sk-typed");
        var wrongAsTp = (await providers.TestAsync(tpEntry)).Snapshot;
        check("A pay-as-you-go key entered as Token Plan points to Xiaomi MiMo API and is not sent",
            !wrongAsTp.LiveQuota && wrongAsTp.Status.Contains("Xiaomi MiMo API") && handler.Hosts.Count == 0);
        secrets.Write(tpEntry.InstanceId, "tp-wrong");
        var tpBad = (await providers.TestAsync(tpEntry)).Snapshot;
        check("Manual MiMo API and Token Plan keys hit their endpoints/clusters, block mismatched prefixes without HTTP, and redact rejected keys",
            apiOk.LiveQuota && apiOk.Metrics.Select(m => m.Id).ToHashSet().SetEquals(["total", "cash", "gift", "month"])
            && tpBlockedOnApi && tpOk is { LiveQuota: true, Plan: "Lite" } && handler.Hosts.Contains("token-plan-sgp.xiaomimimo.com")
            && !wrongAsTp.LiveQuota && !tpBad.LiveQuota && !tpBad.Status.Contains("tp-wrong"));

        var data = Path.Combine(root, "mimo-linked"); Directory.CreateDirectory(data);
        var dbPath = Path.Combine(data, "mimocode.db"); var auth = Path.Combine(data, "auth.json");
        File.WriteAllText(auth, """
            {"xiaomi":{"type":"api","key":"sk-typed","metadata":{"base_url":"https://api.xiaomimimo.com/v1"}},
             "xiaomi-token-plan-sgp":{"type":"api","key":"tp-typed","metadata":{"base_url":"https://token-plan-sgp.xiaomimimo.com/v1"}},
             "xiaomi-other":{"type":"api","key":"sk-elsewhere","metadata":{"base_url":"https://example.com/v1"}},
             "xiaomi-plain":{"type":"api","key":"sk-plain","metadata":{"base_url":"http://api.xiaomimimo.com/v1"}},
             "openai":{"type":"api","key":"sk-openai","metadata":{"base_url":"https://api.xiaomimimo.com/v1"}}}
            """);
        var keys = MiMoUsage.ReadLinkedKeys(dbPath);
        var linkedSettings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.MiMoLinked }] }; linkedSettings.Normalize();
        using var service = new UsageService(new Desktop(null), new DataLocations("", "", "", "", "") { MiMoDatabase = dbPath }, http, () => now);
        async Task<ProviderSnapshot> RefreshLinked() => (await service.RefreshAsync(linkedSettings)).Single(s => s.Id == ProviderId.MiMoLinked);
        var both = await RefreshLinked();
        File.WriteAllText(auth, """{"xiaomi":{"type":"api","key":"sk-wrong","metadata":{"base_url":"https://api.xiaomimimo.com/v1"}},"xiaomi-token-plan-sgp":{"type":"api","key":"tp-typed","metadata":{"base_url":"https://token-plan-sgp.xiaomimimo.com/v1"}}}""");
        var partial = await RefreshLinked();
        File.Delete(auth);
        var disconnected = await RefreshLinked();
        check("MiMoLinked filters auth.json to HTTPS Xiaomi hosts, reads combined quotas, keeps valid key on partial 401, and disconnects on removal",
            keys.Count == 2 && keys[0] is { TokenPlan: true } && !keys[0].ToString().Contains("typed")
            && both is { LiveQuota: true, Plan: "Lite" } && both.Metrics.Select(m => m.Id).ToHashSet().SetEquals(["token-plan", "total", "cash", "gift", "month"])
            && partial.LiveQuota && partial.Metrics.Single().Id == "token-plan" && !partial.Status.Contains("sk-wrong")
            && !disconnected.LiveQuota && disconnected.Metrics.Count == 0);
    }

    sealed class Flow(bool signedIn) : HttpMessageHandler
    {
        public readonly List<(string Path, string Cookie)> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add((uri.AbsolutePath, request.Headers.TryGetValues("Cookie", out var c) ? string.Join("; ", c) : ""));
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            switch (uri.AbsolutePath)
            {
                case "/api/user/xiaomi/me": response.Headers.Location = new Uri("https://account.xiaomi.com/pass/serviceLogin?sid=mimopc&callback=x"); break;
                case "/pass/serviceLogin":
                    response.Headers.Location = signedIn ? new Uri("https://mimo-server-cn.xiaomimimo.com/api/sts?followup=x") : new Uri("https://account.xiaomi.com/fe/service/login");
                    response.Headers.TryAddWithoutValidation("Set-Cookie", signedIn ? "passToken=pt2; Domain=account.xiaomi.com" : "passToken=; Max-Age=0");
                    break;
                case "/api/sts": response.StatusCode = HttpStatusCode.TemporaryRedirect; response.Headers.TryAddWithoutValidation("Set-Cookie", "serviceToken=new; Path=/"); break;
            }
            return Task.FromResult(response);
        }
    }
    sealed class DesktopApi(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public readonly List<string> Cookies = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Cookies.Add(request.Headers.TryGetValues("Cookie", out var values) ? string.Join("; ", values) : "");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
    sealed class PlatformApi : HttpMessageHandler
    {
        public readonly List<string> Hosts = [];
        public readonly List<string> Paths = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!; var key = request.Headers.Authorization?.ToString() ?? "";
            lock (Hosts) { Hosts.Add(uri.Host); Paths.Add(uri.PathAndQuery); }
            var body = (uri.Host, uri.AbsolutePath, key) switch
            {
                ("api.xiaomimimo.com", "/v1/platform/balance", "Bearer sk-typed") => BalanceJson,
                ("api.xiaomimimo.com", "/v1/platform/usage/daily", "Bearer sk-typed") => DailyJson,
                ("token-plan-sgp.xiaomimimo.com", "/v1/platform/token_plan", "Bearer tp-typed") => PlanJson,
                _ => null
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"message":"Invalid API Key"}}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
    sealed class Desktop(string? session) : IDesktopSources
    {
        public List<string?[]> Rows = [];
        public string? ReadMiMoSession() => session;
        public void SaveMiMoSession(string value) { }
        public IReadOnlyList<string?[]>? QueryDatabase(string database, string sql) => Rows;
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
    }
    sealed class Secrets : IProviderSecrets
    {
        private readonly Dictionary<Guid, string> _values = [];
        public string Read(Guid instanceId) => _values.GetValueOrDefault(instanceId, "");
        public void Write(Guid instanceId, string secret) => _values[instanceId] = secret;
        public void Delete(Guid instanceId) => _values.Remove(instanceId);
    }
}
