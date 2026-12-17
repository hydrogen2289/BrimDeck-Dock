using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

static class KimiUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var profile = Path.Combine(root, "kimi-profile");
        var home = Path.Combine(root, "kimi-home");
        Directory.CreateDirectory(home);
        var locations = DataLocations.Resolve(profile, root, root, null, null, null, null, home);

        // Base URL & region resolution + credential filename safety.
        File.WriteAllText(KimiUsage.Config(home), """
            [providers."managed:kimi-code"]
            type = "kimi"
            base_url = "https://api.kimi.ai/coding/v1/" # overseas
            """);
        bool baseUrlsOk = locations.KimiHome == home
            && DataLocations.Resolve(profile, root, root, null, null, null, null, "relative\\kimi").KimiHome == Path.Combine(profile, ".kimi-code")
            && KimiUsage.BaseUrl(home, null) == "https://api.kimi.ai/coding/v1"
            && KimiUsage.BaseUrl(home, "https://gateway.example/coding/v1") == "https://gateway.example/coding/v1"
            && KimiUsage.BaseUrl(home, "http://gateway.example/v1") == "https://api.kimi.ai/coding/v1"
            && KimiUsage.BaseUrl(home, "http://127.0.0.1:8080/v1") == "http://127.0.0.1:8080/v1"
            && KimiUsage.ConfiguredBaseUrl("[providers.'managed:kimi-code']\nbase_url='https://a.example/v1'") == "https://a.example/v1"
            && KimiUsage.ConfiguredBaseUrl("[providers.\"managed:kimi-code\".extra]\nbase_url = \"https://b.example\"") is null;
        File.Delete(KimiUsage.Config(home));
        KimiService Svc(KimiEnvironment? env = null) => KimiUsage.Service(home, env ?? new());
        bool defaultCn = Svc() == new KimiService(KimiUsage.DefaultBaseUrl, false, "kimi-code");
        File.WriteAllText(KimiUsage.Config(home), GlobalConfig);
        bool globalCfg = Svc() == new KimiService(KimiUsage.GlobalBaseUrl, true, GlobalKey);
        File.Delete(KimiUsage.Config(home));
        File.WriteAllText(Path.Combine(home, "region"), "global\n");
        bool regionFile = Svc() is { BaseUrl: KimiUsage.GlobalBaseUrl, Global: true } && Svc(new(RegionMarker: "off")).Global == false;
        File.WriteAllText(KimiUsage.Config(home), ChinaConfig);
        bool cnBeatsRegion = !Svc().Global;
        File.Delete(KimiUsage.Config(home)); File.Delete(Path.Combine(home, "region"));
        check("Kimi resolves home, config.toml/env URLs, kimi.com vs kimi.ai regions, and rejects traversal credential names",
            baseUrlsOk && defaultCn && globalCfg && regionFile && cnBeatsRegion
            && Svc(new(OAuthHost: "https://auth.kimi.ai")) == new KimiService(KimiUsage.GlobalBaseUrl, true, KimiUsage.CredentialKey(KimiUsage.GlobalOAuthHost, KimiUsage.DefaultBaseUrl))
            && KimiUsage.CredentialName("oauth/kimi-code") == "kimi-code"
            && KimiUsage.CredentialName("oauth/../x") is null && KimiUsage.CredentialName("c:\\x") is null);

        // Quota & boosterWallet parsing.
        var current = KimiUsage.Usages(Parse("""
            {"limits":[{"window":{"duration":300,"timeUnit":"TIME_UNIT_MINUTE"},"detail":{"limit":"100","used":"31","remaining":"69","resetTime":"2026-10-24T07:48:59Z"}}],
             "usages":{"limit_5h":{"used_ratio":0.306,"reset_time":"2026-10-24T07:48:58Z"},"limit_month_total":{"used_ratio":0.0122,"reset_time":"2026-11-24T00:00:00Z"},"limit_month_code":{"used_ratio":0.5}}}
            """));
        var weekly = KimiUsage.Usages(Parse("""{"usages":{"limit_7d":{"used_ratio":"0.5","reset_time":"2026-10-30T00:00:00Z"},"limit_5h":{"used_ratio":1.2}}}"""));
        var legacy = KimiUsage.Usages(Parse("""
            {"usage":{"limit":"1000","used":"250","remaining":"750","resetTime":"2026-10-30T00:00:00Z"},
             "limits":[{"window":{"duration":300,"timeUnit":"TIME_UNIT_MINUTE"},"detail":{"limit":"100","remaining":"69","resetTime":"2026-10-24T07:48:59Z"}},
                       {"window":{"duration":2,"timeUnit":"TIME_UNIT_HOUR"},"detail":{"limit":"10","used":"5"}}]}
            """));
        bool nonObjRejected; try { KimiUsage.Usages(Parse("[]")); nonObjRejected = false; } catch (InvalidDataException) { nonObjRejected = true; }
        var booster = KimiUsage.Usages(Parse("""
            {"usages":{"limit_5h":{"used_ratio":0.1}},
             "boosterWallet":{"balance":{"type":"BOOSTER","amount":"20000000000","amountLeft":"10000000000"},"monthlyChargeLimitEnabled":true,
               "monthlyChargeLimit":{"currency":"USD","priceInCents":"20000"},"monthlyUsed":{"currency":"USD","priceInCents":"5000"}}}
            """));
        var usdBooster = KimiUsage.Usages(Parse("""{"usages":{"limit_5h":{"used_ratio":0.1}},"boosterWallet":{"balance":{"type":"BOOSTER","amount":"5000000000"},"monthlyChargeLimitEnabled":false}}"""), "USD");
        check("Kimi parses current/7d/legacy quotas, booster wallets, and rejects empty or non-object payloads",
            current.Count == 2 && Math.Abs(current[0].Percent!.Value - 30.6) < 1e-9 && current[1].Window == 43200
            && weekly.Count == 2 && weekly[0].Percent == 100 && weekly[1] is { Window: 10080, Percent: 50 }
            && legacy.Count == 3 && legacy[0] is { Window: 120, Percent: 50 } && Math.Abs(legacy[1].Percent!.Value - 31) < 1e-9 && legacy[2].Percent == 25
            && KimiUsage.Usages(Parse("{}")).Count == 0 && nonObjRejected
            && booster.Count == 3 && booster[1] is { Kind: MetricKind.Balance, Amount: 100m, Total: 200m, Currency: "USD" } && booster[2] is { Kind: MetricKind.Spend, Amount: 50m }
            && usdBooster[1] is { Amount: 0m, Total: 50m, Currency: "USD" }
            && KimiUsage.Usages(Parse("""{"usages":{"limit_5h":{"used_ratio":0.1}},"boosterWallet":{"balance":{"type":"OTHER","amount":"100000000"}}}""")).Count == 1
            && KimiUsage.ModelName("kimi-code/k4-preview") == "k4-preview");

        await Prices(root, check);
        Sessions(root, check);
        await Service(root, locations, home, check);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Record(string? agent, string model, long time, long input, long output, long read, long write, string scope = "turn") =>
        "{\"type\":\"usage.record\"" + (agent is null ? "" : ",\"agentId\":\"" + agent + "\"") + ",\"model\":\"" + model +
        $"\",\"usage\":{{\"inputOther\":{input},\"output\":{output},\"inputCacheRead\":{read},\"inputCacheCreation\":{write}}},\"usageScope\":\"{scope}\",\"time\":{time}}}";

    private static void Sessions(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "kimi-sessions");
        var now = DateTimeOffset.Now; var start = now.AddDays(-1);
        long t = now.AddMinutes(-30).ToUnixTimeMilliseconds();
        var main = Path.Combine(KimiSessions.Folder(home), "wd_project", "session_a", "agents", "main", "wire.jsonl");
        var sub = Path.Combine(KimiSessions.Folder(home), "wd_project", "session_a", "agents", "sub-1", "wire.jsonl");
        var copy = Path.Combine(KimiSessions.Folder(home), "wd_other", "session_b", "agents", "main", "wire.jsonl");
        var stray = Path.Combine(KimiSessions.Folder(home), "wd_project", "session_a", "wire.jsonl");
        foreach (var f in new[] { main, sub, copy, stray }) Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        var first = Record("main", "kimi-code/k3.1-pro", t, 1658, 267, 19712, 0);
        File.WriteAllText(main, string.Join("\n", ["\uFEFF{\"type\":\"turn.begin\",\"time\":" + (t - 10) + "}", first,
            "{\"type\":\"step.end\",\"usage\":{\"inputOther\":1658,\"output\":267,\"inputCacheRead\":19712,\"inputCacheCreation\":0},\"time\":" + t + "}",
            Record("main", "kimi-code/k3.1-pro", t + 1000, 100, 50, 0, 10, "session"), "{\"type\":\"usage.record\",broken", ""]));
        File.WriteAllText(sub, Record(null, "kimi-code/k3-mini", t + 2000, 10, 5, 0, 0) + "\n");
        File.WriteAllText(copy, first + "\n" + Record("main", "kimi-code/k3.1-pro", t - 3 * 86_400_000L, 1, 1, 0, 0) + "\n");
        File.WriteAllText(stray, Record("main", "kimi-code/k3.1-pro", t, 999, 999, 0, 0) + "\n");

        var reader = new KimiSessions(4096);
        var snap = new ProviderSnapshot(ProviderId.Kimi); reader.Read(snap, home, start, now);
        var byModel = snap.Entries.GroupBy(e => e.Model).ToDictionary(g => g.Key, g => g.ToList());
        var added = Record("main", "kimi-code/k3.1-pro", t + 5000, 7, 3, 0, 0);
        File.AppendAllText(main, added[..20]);
        var waitSnap = new ProviderSnapshot(ProviderId.Kimi); reader.Read(waitSnap, home, start, now.AddMinutes(1));
        File.AppendAllText(main, added[20..] + "\n{\"type\":\"llm.request\",\"body\":\"" + new string('x', 10_000) + "\"}\n{\"type\":\"usage.record\",\"padding\":\"" + new string('y', 10_000) + "\"}\n" + Record("main", "kimi-code/k3.1-pro", t + 6000, 1, 1, 0, 0) + "\n");
        var appSnap = new ProviderSnapshot(ProviderId.Kimi); reader.Read(appSnap, home, start, now.AddMinutes(1));
        var laterSnap = new ProviderSnapshot(ProviderId.Kimi); reader.Read(laterSnap, home, DateTimeOffset.FromUnixTimeMilliseconds(t + 1500), now.AddMinutes(1));
        File.WriteAllText(main, first + "\n");
        var truncSnap = new ProviderSnapshot(ProviderId.Kimi); reader.Read(truncSnap, home, start, now.AddMinutes(1));
        var missSnap = new ProviderSnapshot(ProviderId.Kimi); reader.Read(missSnap, Path.Combine(root, "kimi-missing"), start, now);
        check("Kimi sessions deduplicate copies/step.end, read incrementally across partial/oversized/truncated lines, and mark missing unavailable",
            snap.Entries.Count == 3 && !snap.UsageComplete && snap.UsageAvailable
            && byModel["kimi-k3.1-pro"].Sum(e => e.Input) == 1758 && byModel["kimi-k3.1-pro"].Sum(e => e.CacheRead) == 19712
            && snap.Entries.Any(e => e.Key.StartsWith("kimi:sub-1:", StringComparison.Ordinal))
            && waitSnap.Entries.Count == 3 && appSnap.Entries.Count == 5 && appSnap.UsageNote.Contains("2 处记录未能读取")
            && laterSnap.Entries.Count == 3 && truncSnap.Entries.Count == 2 && truncSnap.UsageComplete && !missSnap.UsageAvailable);
    }

    private static async Task Prices(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "kimi-prices"); Directory.CreateDirectory(folder);
        static TokenPrices Price(int n, bool write = false) => new(n * 1e-6m, n * 5e-6m, n * 1e-7m, write ? n * 1.25e-6m : null, null);
        static string Json(TokenPrices p) => $$"""{"prompt":"{{p.Input}}","completion":"{{p.Output}}","input_cache_read":"{{p.CacheRead}}"{{(p.CacheWrite is { } w ? $",\"input_cache_write\":\"{w}\"" : "")}}}""";
        var catalog = new[] { ("moonshotai/kimi-k3", 1), ("moonshotai/kimi-k3.1-pro", 6), ("moonshotai/kimi-k2.7-code", 1) };
        string catalogJson = "{\"data\":[" + string.Join(",", catalog.Select(x => $$"""{"id":"{{x.Item1}}","pricing":{{Json(Price(x.Item2))}}}""")) + "]}";
        static string Endpoint(string provider, string tag, TokenPrices p) => $$"""{"provider_name":"{{provider}}","tag":"{{tag}}","status":0,"pricing":{{Json(p)}}}""";
        static string Endpoints(params string[] items) => "{\"data\":{\"id\":\"x\",\"endpoints\":[" + string.Join(",", items) + "]}}";
        var k3 = Endpoints(Endpoint("Wafer", "wafer", Price(1)), Endpoint("Moonshot AI", "moonshotai/mxfp4", Price(3, true)));
        var k31 = Endpoints(Endpoint("Moonshot AI", "moonshotai/batch", Price(1)), Endpoint("Moonshot AI", "moonshotai/mxfp4", Price(2)), Endpoint("Moonshot AI", "moonshotai/highspeed", Price(4)));
        bool fail = false, failEndpoints = false;
        using var server = new PriceServer(uri => fail || failEndpoints && uri.AbsolutePath.EndsWith("/endpoints", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") }
            : Reply(uri.AbsolutePath switch { "/api/v1/models" => catalogJson, "/api/v1/models/moonshotai/kimi-k3/endpoints" => k3, "/api/v1/models/moonshotai/kimi-k3.1-pro/endpoints" => k31, _ => "{}" }));
        using var http = new HttpClient(server);
        var entry = new TokenEntry("kimi:main:1:x:1000:2000:0:100", DateTimeOffset.Now, "", 1000, 2000, 0, 0, 100);
        static decimal Cost(TokenPrices p, long write = 0) => 1000 * p.Input + 100 * p.Output + 2000 * p.CacheRead!.Value + write * (p.CacheWrite ?? 0);

        bool beforeOfficialOk, officialOk;
        using (var first = new Pricing(folder, http))
        {
            failEndpoints = true; await first.RefreshAsync();
            beforeOfficialOk = first.Estimate(entry with { Model = "kimi-k3" }) is null && first.Estimate(new TokenEntry("dsh:x", DateTimeOffset.Now, "moonshotai/kimi-k3", 1000, 2000, 0, 0, 100)) == Cost(Price(1));
            failEndpoints = false; await first.RefreshAsync(force: true);
            decimal? Est(string raw, long write = 0) => first.Estimate(entry with { Model = KimiUsage.ModelName(raw), CacheWrite = write });
            officialOk = Est("kimi-code/k3", 300) == Cost(Price(3, true), 300) && Est("kimi-code/k3-256k", 300) == Cost(Price(3, true), 300)
                && Est("kimi-code/k3.1-pro") == Cost(Price(2)) && Est("kimi-code/k3.1-pro-highspeed") == Cost(Price(4))
                && Est("kimi-code/k3.1-pro", 300) is null && Est("kimi-code/kimi-for-coding") is null
                && first.Estimate(new TokenEntry("dsh:x", DateTimeOffset.Now, "k3-256k", 1000, 2000, 0, 0, 100)) is null;
        }
        fail = true;
        using var pricing = new Pricing(folder, http); await pricing.RefreshAsync();
        decimal? Again(string raw) => pricing.Estimate(entry with { Model = KimiUsage.ModelName(raw) });
        bool persistedOk = Again("kimi-code/k3") == Cost(Price(3, true)) && Again("kimi-code/k3.1-pro-highspeed") == Cost(Price(4));
        fail = false; k3 = Endpoints(Endpoint("Wafer", "wafer", Price(1))); await pricing.RefreshAsync(force: true);
        check("Kimi Code uses Moonshot AI official prices (incl. k3-256k & highspeed), keeps saved prices offline, and honors manual overrides",
            beforeOfficialOk && officialOk && persistedOk && Again("kimi-code/k3") == Cost(Price(3, true))
            && pricing.TrySetManual("moonshotai/kimi-k3", Price(7), true, out _) && Again("kimi-code/k3-256k") == Cost(Price(7))
            && pricing.TrySetManual("k3-256k", Price(9), false, out _) && Again("kimi-code/k3-256k") == Cost(Price(9)) && Again("kimi-code/k3") == Cost(Price(7)));
    }

    private const string GlobalKey = "kimi-code-env-0e4f99c69cc27850";
    private const string GlobalConfig = """
        [providers."managed:kimi-code"]
        base_url = "https://api.kimi.ai/coding/v1"
        type = "kimi"
        [providers."managed:kimi-code".oauth]
        storage = "file"
        key = "oauth/kimi-code-env-0e4f99c69cc27850"
        oauth_host = "https://auth.kimi.ai"
        """;
    private const string ChinaConfig = """
        [providers."managed:kimi-code"]
        base_url = "https://api.kimi.com/coding/v1"
        type = "kimi"
        [providers."managed:kimi-code".oauth]
        storage = "file"
        key = "oauth/kimi-code"
        """;

    private static string Jwt(string user, string salt) =>
        "eyJhbGciOiJIUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"user_id":"{{user}}","sub":"x","exp":1}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".fixture-" + salt;

    private static async Task Service(string root, DataLocations locations, string home, Action<string, bool> check)
    {
        var sessions = Path.Combine(KimiSessions.Folder(home), "wd_x", "session_x", "agents", "main", "wire.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(sessions)!);
        var now = DateTimeOffset.Parse("2026-10-24T12:00:00+08:00");
        File.WriteAllText(sessions, Record("main", "kimi-code/k3.1-pro", now.AddMinutes(-5).ToUnixTimeMilliseconds(), 100, 20, 1000, 0) + "\n");
        var token = Jwt("user-1", "a");
        void Sign(DateTimeOffset expires, string? value = null) => File.WriteAllText(KimiUsage.Credentials(home),
            $$"""{"access_token":"{{value ?? token}}","refresh_token":"fixture-refresh","expires_at":{{expires.ToUnixTimeSeconds()}}}""");
        var cache = Path.Combine(root, "kimi-brimdeck", KimiQuotaCache.FileName);
        using var handler = new Handler(); using var http = new HttpClient(handler);
        var service = new UsageService(new NoDesktop(), locations, http, () => now, kimiQuotaCache: cache);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Kimi }] }; settings.Normalize();
        async Task<ProviderSnapshot> Refresh() => (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Kimi);

        var unsigned = await Refresh();
        Directory.CreateDirectory(Path.GetDirectoryName(KimiUsage.Credentials(home))!);
        Sign(now.AddMinutes(-1)); var expiredCold = await Refresh();
        Sign(now.AddMinutes(10));
        handler.Respond = req => req.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal)
            ? Reply("""{"user_level_name":"Plus","goods_version":"2","name":"someone"}""")
            : Reply("""{"usages":{"limit_5h":{"used_ratio":0.306,"reset_time":"2026-10-24T07:48:58Z"},"limit_month_total":{"used_ratio":0.0122,"reset_time":"2026-11-24T00:00:00Z"}},"boosterWallet":{"balance":{"type":"BOOSTER","amount":"5000000000","amountLeft":"2000000000"}}}""");
        var live = await Refresh();
        int meCalls = handler.Calls.Count(c => c.Uri.EndsWith("/me", StringComparison.Ordinal));
        await Refresh();
        bool meCached = handler.Calls.Count(c => c.Uri.EndsWith("/me", StringComparison.Ordinal)) == meCalls;
        var stored = File.ReadAllText(cache);
        check("Kimi service reads live quota/membership, caches /me, hides secrets on disk and snapshot, and skips requests when unsigned/expired",
            KimiUsage.Account(token) == "user-1" && KimiUsage.Account("not-a-jwt") == ""
            && unsigned.Entries.Count == 1 && !expiredCold.LiveQuota
            && live.LiveQuota && live.Plan == "Plus" && live.Metrics.Count == 3 && meCached
            && !live.Status.Contains("fixture") && !stored.Contains("fixture") && !stored.Contains("user-1") && !stored.Contains("someone")
            && KimiQuotaCache.Parse(stored, now, KimiQuotaCache.AccountHash(KimiUsage.DefaultBaseUrl, "user-1")) is { Plan: "Plus", Metrics.Count: 3 });

        var readAt = now; now = now.AddMinutes(30); Sign(now.AddMinutes(-5)); int callsBefore = handler.Calls.Count;
        var staleExpired = await Refresh();
        bool noCallsWhenExpired = handler.Calls.Count == callsBefore;
        Sign(now.AddMinutes(10));
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        var stale401 = await Refresh();
        service.Dispose();
        now = DateTimeOffset.Parse("2026-10-25T09:00:00+08:00");
        service = new UsageService(new NoDesktop(), locations, http, () => now, kimiQuotaCache: cache);
        Sign(now.AddMinutes(-5)); var restarted = await Refresh();
        Sign(now.AddMinutes(-5), Jwt("user-2", "b")); var otherAccount = await Refresh();
        Sign(now.AddMinutes(10)); handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.PaymentRequired) { Content = new StringContent("{}") };
        var noPlan402 = await Refresh();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        var missing404 = await Refresh();
        check("Kimi preserves stale cache across expiry/401/restart (dropping reset windows & isolating accounts) and clears cache on 402",
            noCallsWhenExpired && staleExpired.IsStale && staleExpired.Metrics.Count == 3
            && stale401.IsStale && stale401.QuotaTime == readAt
            && restarted.IsStale && restarted.Metrics.Count == 2 && !otherAccount.IsStale && otherAccount.Metrics.Count == 0
            && KimiQuotaCache.Parse(stored, readAt.AddDays(8), KimiQuotaCache.AccountHash(KimiUsage.DefaultBaseUrl, "user-1")) is null
            && KimiQuotaCache.Parse(stored, readAt.AddHours(-1), KimiQuotaCache.AccountHash(KimiUsage.DefaultBaseUrl, "user-1")) is null
            && noPlan402.Metrics.Count == 0 && !File.Exists(cache) && missing404.StatusLabel == Loc.T("暂不可用", "Unavailable"));

        // kimi.ai isolation and region switch.
        File.WriteAllText(KimiUsage.Config(home), GlobalConfig);
        void SignGlobal(DateTimeOffset expires, string value) => File.WriteAllText(KimiUsage.Credentials(home, GlobalKey),
            $$"""{"access_token":"{{value}}","refresh_token":"fixture-refresh","expires_at":{{expires.ToUnixTimeSeconds()}}}""");
        handler.Calls.Clear(); var noGlobalSignIn = await Refresh();
        SignGlobal(now.AddMinutes(10), Jwt("user-3", "g"));
        handler.Respond = req => req.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal)
            ? Reply("""{"user_level_name":"Allegretto","region":"REGION_GLOBAL"}""")
            : Reply("""{"usages":{"limit_5h":{"used_ratio":0.2}},"boosterWallet":{"balance":{"type":"BOOSTER","amount":"500000000","amountLeft":"100000000"}}}""");
        var globalLive = await Refresh();
        File.Delete(KimiUsage.Config(home)); handler.Calls.Clear();
        var backCn = await Refresh();
        service.Dispose();
        check("Kimi global kimi.ai uses its own sign-in, USD wallet, and API host isolated from kimi.com",
            noGlobalSignIn.StatusLabel == Loc.T("未连接", "Not connected")
            && globalLive.Plan == "Allegretto" && globalLive.Source == "Kimi Code · kimi.ai 账户" && globalLive.Metrics[^1].Currency == "USD"
            && backCn.Source == "Kimi Code · kimi.com 账户" && handler.Calls.All(c => c.Uri.StartsWith(KimiUsage.DefaultBaseUrl + "/", StringComparison.Ordinal)));
    }

    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class PriceServer(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply(request.RequestUri!));
    }
    private sealed class NoDesktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Reply("{}");
        public List<(string Uri, string? Authorization)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host is not ("api.kimi.com" or "api.kimi.ai")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });
            lock (Calls) Calls.Add((request.RequestUri.AbsoluteUri, request.Headers.Authorization?.ToString()));
            return Task.FromResult(Respond(request));
        }
    }
}
