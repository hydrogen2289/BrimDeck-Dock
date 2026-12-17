using BrimDeck.Core;

static class ZCodeUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var start = new DateTimeOffset(new DateTime(2026, 9, 20, 0, 0, 0, DateTimeKind.Local));
        long At(int hours) => start.AddHours(hours).ToUnixTimeMilliseconds();
        var entries = ZCodeUsage.Parse([
            ["a", "GLM-5.3", At(1).ToString(), "25000", "200", "20000", "0"],
            ["b", "GLM-5.3", At(2).ToString(), "100", "5", "80", "50"],
            ["c", "GLM-5.3", "not a time", "1", "1", "0", "0"]]).ToList();
        var home = Path.Combine(root, "zcode-home"); Directory.CreateDirectory(Path.Combine(home, "cli", "db")); File.WriteAllText(ZCodeUsage.Database(home), "");
        var locations = DataLocations.Resolve(Path.Combine(root, "home"), root, root, null, null, home);
        var desktop = new Rows([["a", "GLM-5.3", At(1).ToString(), "25000", "200", "20000", "0"]]);
        using var service = new UsageService(desktop, locations, clock: () => start.AddDays(1));
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Claude, UsageSource = ProviderId.ZCode }] };
        var localSnap = (await service.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
        check("ZCode subtracts cached reads, clamps input >= 0, respects ZCODE_HOME, and reads local DB without sign-in",
            entries.Count == 2 && entries[0] is { Input: 5000, CacheRead: 20000, Output: 200, Total: 25200 }
            && entries[1] is { Input: 0, CacheRead: 80, CacheWrite: 20, Output: 5 }
            && locations.ZCodeHome == home && localSnap is { UsageAvailable: true, UsageComplete: true, LiveQuota: false } && localSnap.Entries.Count == 1);

        // Credential decryption: v1, v2 OS/env keys, mixed v1/v2, plain fallback, region isolation, and refusal of missing/wrong/v3/unknown-source keys.
        var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("fixture-secret"));
        string B(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string Seal(string value, byte[] with)
        {
            var iv = new byte[12]; var tag = new byte[16]; var plain = System.Text.Encoding.UTF8.GetBytes(value); var data = new byte[plain.Length];
            using var aes = new System.Security.Cryptography.AesGcm(with, 16); aes.Encrypt(iv, plain, data, tag);
            return B(iv) + "." + B(tag) + "." + B(data);
        }
        string Encrypt(string value) => "enc:v1:" + Seal(value, key);
        string EncryptV2(string value, string source, byte[] with) => $"enc:v2:{source}:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(with))[..24]}:{Seal(value, with)}";
        Directory.CreateDirectory(Path.Combine(home, "v2"));
        void Store(Dictionary<string, string> values) => File.WriteAllText(ZCodeUsage.Credentials(home), System.Text.Json.JsonSerializer.Serialize(values));
        const string oldKey = "account-provider:coding-plan:account:bigmodel-individual-coding-plan:account:2:api-key";
        Store(new() { ["oauth:active_provider"] = Encrypt("zai"), ["zcodejwttoken"] = Encrypt("jwt"), ["oauth:zai:access_token"] = Encrypt("access"), [oldKey] = Encrypt("old-key"), ["account-provider:coding-plan:account:zai-individual-coding-plan:account:1:api-key"] = Encrypt("plan-key") });
        var v1 = ZCodeUsage.ReadAccount(home, "fixture-secret");
        Store(new() { ["oauth:active_provider"] = Encrypt("zai"), [oldKey] = Encrypt("old-key") });
        var noLeak = ZCodeUsage.ReadAccount(home, "fixture-secret");
        var osKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var keyName = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(ZCodeUsage.Credentials(home))))) + ".ZCode Credential Encryption";
        string? Stored(string name) => name == keyName ? B(osKey) : null;
        Store(new() { ["oauth:active_provider"] = Encrypt("zai"), ["zcodejwttoken"] = EncryptV2("jwt-2", "os", osKey), ["oauth:zai:access_token"] = Encrypt("access") });
        var mixed = ZCodeUsage.ReadAccount(home, "fixture-secret", Stored);
        Store(new() { ["zcodejwttoken"] = EncryptV2("jwt-env", "env", key) });
        var v2Env = ZCodeUsage.ReadAccount(home, "fixture-secret", _ => null);
        bool Refused(Dictionary<string, string> values, Func<string, string?> store) { Store(values); try { ZCodeUsage.ReadAccount(home, "fixture-secret", store); return false; } catch (InvalidDataException) { return true; } }
        bool refusedAll = Refused(new() { ["zcodejwttoken"] = EncryptV2("jwt-2", "os", osKey) }, _ => null)
            && Refused(new() { ["zcodejwttoken"] = EncryptV2("jwt-2", "os", osKey) }, _ => B(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)))
            && Refused(new() { ["zcodejwttoken"] = "enc:v3:" + Seal("jwt", key) }, Stored)
            && Refused(new() { ["zcodejwttoken"] = EncryptV2("jwt-2", "os", osKey).Replace("enc:v2:os:", "enc:v2:disk:") }, Stored);
        Store(new() { ["zcodejwttoken"] = "plain-jwt" });
        check("ZCode decrypts v1/v2(os+env)/plain credentials, isolates regions, and refuses missing/wrong/unknown-version keys",
            v1 == new ZCodeAccount("zai", "plan-key", "jwt", "access") && noLeak is { Family: "zai", ApiKey: "" }
            && mixed == new ZCodeAccount("zai", "", "jwt-2", "access") && v2Env is { Jwt: "jwt-env" }
            && refusedAll && ZCodeUsage.ReadAccount(home, "fixture-secret", Stored) is { Jwt: "plain-jwt" });

        // McpMetric, StartPlan, and LatestResponse background cache.
        var mcp = ZCodeUsage.McpMetric(System.Text.Json.JsonDocument.Parse("""{"code":0,"data":{"next_refresh_at":1790208000,"total_usage":{"used":12,"limit":1000,"remaining":988}}}""").RootElement);
        var startPlan = ZCodeUsage.StartPlan(System.Text.Json.JsonDocument.Parse("""
            {"code":0,"data":{"plans":[
              {"user_plan_id":"upl_a","name":"Example Plan","status":"active","ends_at":1790500000,"entitlements":[{"entitlement_id":"ent-a","period":"one_time"}]},
              {"user_plan_id":"upl_b","name":"Daily","status":"active","ends_at":1791000000,"entitlements":[{"entitlement_id":"ent-b","period":"daily"}]},
              {"user_plan_id":"upl_c","name":"Old","status":"expired","ends_at":1790000000,"entitlements":[{"entitlement_id":"ent-c","period":"one_time"}]}],
             "balances":[
              {"user_plan_id":"upl_a","entitlement_id":"ent-a","show_name":"GLM-5.3-Flash","total_units":1000000,"used_units":25000,"remaining_units":975000,"expires_at":1790500000},
              {"user_plan_id":"upl_b","entitlement_id":"ent-b","show_name":"GLM-5.3","total_units":1000,"remaining_units":400,"period_end":1790280000,"expires_at":1791000000},
              {"user_plan_id":"upl_c","entitlement_id":"ent-c","show_name":"Old","total_units":10,"used_units":1,"expires_at":1790000000}]}}
            """).RootElement, DateTimeOffset.FromUnixTimeSeconds(1790200000));
        var latest = new LatestResponse(); var slow = new TaskCompletionSource();
        bool Accept(System.Text.Json.JsonElement r) => r.GetProperty("code").GetInt32() == 0;
        System.Text.Json.JsonElement Json(string t) => System.Text.Json.JsonDocument.Parse(t).RootElement.Clone();
        Func<CancellationToken, Task<System.Text.Json.JsonElement>> load = async _ => { await slow.Task; return Json("""{"code":0,"n":1}"""); };
        bool timedOutNull; using (var cts = new CancellationTokenSource(50)) timedOutNull = await latest.GetAsync("a", load, Accept, cts.Token) is null;
        slow.SetResult(); await Task.Delay(20);
        var fresh = await latest.GetAsync("a", load, Accept, new CancellationToken(true));
        var keptOn401 = await latest.GetAsync("a", _ => throw new HttpRequestException(null, null, System.Net.HttpStatusCode.Unauthorized), Accept, default);
        var keptOnCode = await latest.GetAsync("a", _ => Task.FromResult(Json("""{"code":3001}""")), Accept, default);
        var otherAcct = await latest.GetAsync("b", _ => throw new HttpRequestException(), Accept, default);
        check("ZCode parses MCP/StartPlan grants and LatestResponse caches slow/failing responses per account",
            mcp is { Kind: MetricKind.Count, Used: 12, Total: 1000 } && mcp.ResetAt == DateTimeOffset.FromUnixTimeSeconds(1790208000)
            && startPlan.Plan == "Example Plan" && startPlan.Metrics.Count == 2 && startPlan.Metrics[0] is { Used: 25000, ResetAt: null, ExpiresAt: not null }
            && startPlan.Metrics[1] is { Used: 600, ResetAt: not null }
            && timedOutNull && fresh?.GetProperty("n").GetInt32() == 1
            && keptOn401?.GetProperty("n").GetInt32() == 1 && keptOnCode?.GetProperty("code").GetInt32() == 0 && otherAcct is null);

        // ZCode 3.18.2 Coding Plan sign-in flow: bare bigmodel vs Bearer Z.ai, stored plan key precedence, stale/re-login, unknown enc:v3 & unreadable DB.
        Store(new() { ["oauth:active_provider"] = "bigmodel", ["zcodejwttoken"] = "jwt", ["oauth:bigmodel:access_token"] = "sign-in" });
        var web = new Web(start.AddDays(1).AddHours(1).ToUnixTimeMilliseconds());
        bool cnOk, noPlanOk, downStale, expStale, reloginOk;
        using (var http = new HttpClient(web))
        using (var signedIn = new UsageService(desktop, locations, http, () => start.AddDays(1)))
        {
            var r1 = (await signedIn.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
            cnOk = r1.Plan == "Lite" && r1.Metrics.Any(m => m is { Window: 300, Percent: 14 })
                && web.Requests.Any(r => r.Uri == "https://open.bigmodel.cn/api/monitor/usage/quota/limit" && r.Authorization == "sign-in");
            web.NoPlan = true; var r2 = (await signedIn.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
            noPlanOk = r2.Metrics.Count == 0 && r2.StatusLabel == "未连接" && !r2.IsStale;
            web.NoPlan = false; web.Down = true; var r3 = (await signedIn.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
            downStale = r3.IsStale && r3.Metrics.Any(m => m is { Window: 300, Percent: 14 });
            web.Down = false; web.Expired = true; var r4 = (await signedIn.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
            expStale = r4.IsStale && r4.Metrics.Any(m => m is { Window: 300, Percent: 14 });
            Store(new() { ["oauth:active_provider"] = "bigmodel", ["zcodejwttoken"] = "jwt", ["oauth:bigmodel:access_token"] = "sign-in-again" });
            web.Expired = false; var r5 = (await signedIn.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
            reloginOk = !r5.IsStale && web.Requests.Last(r => r.Uri.EndsWith("/quota/limit")).Authorization == "sign-in-again";
        }
        Store(new() { ["oauth:active_provider"] = "zai", ["zcodejwttoken"] = "jwt", ["oauth:zai:access_token"] = "sign-in" });
        var zaiWeb = new Web(start.AddDays(1).AddHours(1).ToUnixTimeMilliseconds());
        using (var http = new HttpClient(zaiWeb)) using (var g = new UsageService(desktop, locations, http, () => start.AddDays(1)))
            await g.RefreshAsync(settings, usageStart: start.LocalDateTime);
        Store(new() { ["oauth:active_provider"] = "bigmodel", ["zcodejwttoken"] = "jwt", ["oauth:bigmodel:access_token"] = "sign-in", [oldKey] = "plan-key" });
        var keyWeb = new Web(start.AddDays(1).AddHours(1).ToUnixTimeMilliseconds());
        using (var http = new HttpClient(keyWeb)) using (var k = new UsageService(desktop, locations, http, () => start.AddDays(1)))
            await k.RefreshAsync(settings, usageStart: start.LocalDateTime);
        Store(new() { ["zcodejwttoken"] = "enc:v3:" + Seal("jwt", key) });
        var badEnc = (await service.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
        desktop.Result = null;
        var badDb = (await service.RefreshAsync(settings, usageStart: start.LocalDateTime)).Single(s => s.Id == ProviderId.ZCode);
        check("ZCode 3.18.2 Coding Plan uses bare/Bearer/plan-key auth, keeps stale on outage/401, reloads re-login, and flags unknown encryption/DB errors",
            cnOk && noPlanOk && downStale && expStale && reloginOk
            && zaiWeb.Requests.Any(r => r.Uri == "https://api.z.ai/api/monitor/usage/quota/limit" && r.Authorization == "Bearer sign-in")
            && keyWeb.Requests.Where(r => r.Uri.EndsWith("/quota/limit")).Select(r => r.Authorization).SequenceEqual(["plan-key"])
            && badEnc.StatusLabel == "数据不可用" && !badDb.UsageComplete && badDb.Entries.Count == 0);
    }

    private sealed class Web(long reset) : HttpMessageHandler
    {
        public bool NoPlan { get; set; }
        public bool Down { get; set; }
        public bool Expired { get; set; }
        public List<(HttpMethod Method, string Uri, string Authorization)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            lock (Requests) Requests.Add((request.Method, uri, request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : ""));
            if (!uri.EndsWith("/api/monitor/usage/quota/limit")) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            if (Down) throw new HttpRequestException("offline");
            if (Expired) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
            var limits = NoPlan ? "" : $$$"""{"type":"TIME_LIMIT","unit":5,"number":1,"usage":100,"currentValue":34,"percentage":34,"nextResetTime":{{{reset}}}},{"type":"TOKENS_LIMIT","unit":3,"number":5,"percentage":14,"nextResetTime":{{{reset}}}}""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"code":200,"success":true,"data":{"level":"lite","limits":[""" + limits + "]}}", System.Text.Encoding.UTF8, "application/json") });
        }
    }
    private sealed class Rows(IReadOnlyList<string?[]> rows) : IDesktopSources
    {
        public IReadOnlyList<string?[]>? Result { get; set; } = rows;
        public IReadOnlyList<string?[]>? QueryDatabase(string database, string sql) => Result;
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }
}
