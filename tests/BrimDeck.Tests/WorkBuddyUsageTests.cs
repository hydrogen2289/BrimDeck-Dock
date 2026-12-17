using System.Net;
using System.Text.Json;
using BrimDeck.Core;

static class WorkBuddyUsageTests
{
    private const string TrialSummary = """
        {"code":0,"msg":"OK","data":{"Packages":[{"PackageCode":"TCACA_code_008_cfWoLwvjU4","CycleTotalCapacity":"500","CycleRemainCapacity":"420","CycleUsedCapacity":"80","CapacityUnit":"credits"},
           {"PackageCode":"TCACA_code_009_0XmEQc2xOf","CycleTotalCapacity":"200","CycleRemainCapacity":"200","CycleUsedCapacity":"0","CapacityUnit":"credits"}],
         "TotalCredits":"500","SubscriptionPackageName":"体验版","IsPaidUser":false,
         "CreditGroups":[{"Kind":"plan_base","Name":"套餐基础积分","CycleTotalCapacity":"500","CycleRemainCapacity":"420","CycleUsedCapacity":"80"},
           {"Kind":"addon","Name":"购买积分","CycleTotalCapacity":"200","CycleRemainCapacity":"200","CycleUsedCapacity":"0"}]}}
        """;

    public static async Task Run(string root, Action<string, bool> check)
    {
        // LogReader for WorkBuddy CN & WorkBuddy AI + Pricing PriceModel fallback.
        var home = Path.Combine(root, "workbuddy-home");
        var folder = Path.Combine(home, "projects", "c-Users-test-WorkBuddy-2026-11-13"); Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "session.jsonl");
        var now = DateTimeOffset.Now; var time = now.AddMinutes(-1).ToUnixTimeMilliseconds();
        string Reply(string messageId, int step, string model = "hy4-free") => JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString(), timestamp = time, type = "message", role = "assistant",
            providerData = new
            {
                messageId, stepSeq = step, model, requestModelId = "hy4free", requestModelName = "Hy4",
                rawUsage = new { prompt_tokens = 31505, completion_tokens = 1103, total_tokens = 32608, prompt_tokens_details = new { cached_tokens = 13312 } },
                usage = new { inputTokens = 31505, outputTokens = 1103, inputTokensDetails = new[] { new { cached_tokens = 13312 } } }
            },
            status = "completed"
        });
        var summaryOnly = JsonSerializer.Serialize(new { id = "s1", timestamp = time, type = "message", role = "assistant", providerData = new { messageId = "m2", stepSeq = 1, model = "glm-5.2", usage = new { inputTokens = 500, outputTokens = 40, inputTokensDetails = new[] { new { cached_tokens = 200 } } } } });
        File.WriteAllText(file, Reply("m1", 1) + "\n" + Reply("m1", 2) + "\n" + summaryOnly + "\n");
        File.WriteAllText(Path.Combine(folder, "copy.jsonl"), Reply("m1", 1) + "\n");
        var reader = new LogReader();
        var data = reader.Read(ProviderId.WorkBuddy, home, now);
        var aiHome = Path.Combine(root, "workbuddy-ai-home"); var aiFolder = Path.Combine(aiHome, "projects", "p"); Directory.CreateDirectory(aiFolder);
        File.WriteAllText(Path.Combine(aiFolder, "session.jsonl"), JsonSerializer.Serialize(new { id = "a1", timestamp = time, type = "message", role = "assistant", providerData = new { messageId = "m1", stepSeq = 1, model = "glm-5.3", requestModelName = "GLM-5.3", rawUsage = new { prompt_tokens = 1000, completion_tokens = 50, prompt_tokens_details = new { cached_tokens = 400 } } } }) + "\n");
        var aiEntry = reader.Read(ProviderId.WorkBuddyAi, aiHome, now).Entries.Single();
        var priceFolder = Path.Combine(root, "workbuddy-prices"); Directory.CreateDirectory(priceFolder);
        TokenPrices Price(int n) => new(n * .000001m, n * .000005m, n * .0000001m, null, null);
        File.WriteAllText(Path.Combine(priceFolder, "model-prices.json"), JsonSerializer.Serialize(new { updatedAt = DateTimeOffset.UtcNow.AddHours(-1), models = new[] { new ModelPrice("tencent/hy4", Price(1), []), new ModelPrice("z-ai/glm-5.2", Price(2), []) } }));
        using var pricing = new Pricing(priceFolder);
        var pEntry = new TokenEntry("wb:test", now, "hy4-free", 1000, 2000, 0, 0, 100);
        decimal Cost(int n) { var p = Price(n); return 1000 * p.Input + 100 * p.Output + 2000 * p.CacheRead!.Value; }
        check("WorkBuddy & WorkBuddy AI deduplicate steps, separate cached prompt tokens, fall back to summary, and price by PriceModel",
            data.Entries.Count == 3 && data.Entries.First() is { Input: 18193, CacheRead: 13312, Output: 1103, Model: "hy4-free", PriceModel: "Hy4" }
            && data.Entries.Single(e => e.Model == "glm-5.2") is { Input: 300, CacheRead: 200, Output: 40 }
            && reader.Read(ProviderId.WorkBuddy, home, now, now.LocalDateTime.Date.AddDays(1)).Entries.Count == 0
            && !reader.Read(ProviderId.WorkBuddy, Path.Combine(root, "no-workbuddy"), now).UsageAvailable
            && aiEntry is { Input: 600, CacheRead: 400, Output: 50, PriceModel: "GLM-5.3" } && aiEntry.Key.StartsWith("wbai:")
            && pricing.Estimate(pEntry with { PriceModel = "Hy4" }) == Cost(1) && pricing.Estimate(pEntry) is null
            && pricing.Estimate(pEntry with { Model = "glm-5.2", PriceModel = "GLM-5.2 (WorkBuddy)" }) == Cost(2));

        // Quota parsing, login URL pinning, Session round-trip, token renewal, reset/expiry computation, and International edition.
        using var doc = JsonDocument.Parse(TrialSummary);
        var reset = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(8));
        var expires = new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.FromHours(8));
        var parsed = WorkBuddyUsage.Parse(doc.RootElement.Get("data"), new Dictionary<string, WorkBuddyUsage.KindTime> { ["plan_base"] = new(reset, null), ["addon"] = new(null, expires) });
        using var pkgDoc = JsonDocument.Parse("""{"Packages":[{"CycleTotalCapacity":"300","CycleRemainCapacity":"100"},{"CycleTotalCapacity":200,"CycleRemainCapacity":200}]}""");
        check("WorkBuddy parses credit groups, package sum fallback, CST CycleEnd, login URL pinning, and Session serialization",
            parsed.Plan == "体验版" && parsed.Metrics[0] is { Total: 500, Used: 80, ExpiresAt: null } && parsed.Metrics[0].ResetAt == reset
            && parsed.Metrics[1].ExpiresAt == expires && WorkBuddyUsage.Parse(pkgDoc.RootElement).Metrics.Single() is { Total: 500, Used: 200 }
            && WorkBuddyUsage.CycleEnd("2026-11-30 23:59:59") == new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.FromHours(8)) && WorkBuddyUsage.CycleEnd("") is null
            && WorkBuddyUsage.LoginUrlMatches(WorkBuddyUsage.China, "https://www.workbuddy.cn/login?platform=brimdeck&state=abc", "abc")
            && !WorkBuddyUsage.LoginUrlMatches(WorkBuddyUsage.China, "https://www.workbuddy.cn/login?state=other", "abc")
            && WorkBuddyUsage.LoginUrlMatches(WorkBuddyUsage.International, "https://www.workbuddy.ai/login?platform=brimdeck&state=abc", "abc")
            && !WorkBuddyUsage.LoginUrlMatches(WorkBuddyUsage.International, "https://www.workbuddy.cn/login?platform=brimdeck&state=abc", "abc")
            && WorkBuddyUsage.Session.Parse(new WorkBuddyUsage.Session("a", "r", "u", "www.workbuddy.cn").Serialize()) is { AccessToken: "a", Uid: "u" }
            && WorkBuddyUsage.Session.Parse("{broken") is null);

        await CheckReadingAndInternationalAsync(now, check);
        await CheckKeptReadingAsync(root, check);
    }

    private static async Task CheckReadingAndInternationalAsync(DateTimeOffset now, Action<string, bool> check)
    {
        var cst = now.ToOffset(TimeSpan.FromHours(8));
        string End(int days) => cst.AddDays(days).ToString("yyyy-MM-dd") + " 23:59:59";
        long Valid(int days) => cst.AddDays(days).ToUnixTimeMilliseconds();
        using var handler = new Site(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v2/plugin/auth/token/refresh")
                return request.Headers.GetValues("X-Refresh-Token").Single() switch
                {
                    "old-refresh" => (HttpStatusCode.OK, """{"code":0,"data":{"accessToken":"new-token","refreshToken":"new-refresh","domain":"www.workbuddy.cn"}}"""),
                    "forbidden-refresh" => (HttpStatusCode.Forbidden, "{}"),
                    "bad-request-refresh" => (HttpStatusCode.BadRequest, """{"code":10001}"""),
                    _ => (HttpStatusCode.Unauthorized, """{"code":12153}""")
                };
            if (request.Headers.Authorization?.Parameter != "new-token") return (HttpStatusCode.Unauthorized, "{}");
            return path switch
            {
                "/billing/meter/get-user-resource-summary" => (HttpStatusCode.OK, TrialSummary),
                "/billing/meter/get-user-resource-free-packages" => (HttpStatusCode.OK, "{\"code\":0,\"data\":{\"Accounts\":[{\"PackageCode\":\"TCACA_code_008_cfWoLwvjU4\",\"CycleEndTime\":\"" + End(17) + "\",\"DeductionEndTime\":" + Valid(3000) + "}]}}"),
                "/billing/meter/get-user-resource-paid-packages" => (HttpStatusCode.OK, "{\"code\":0,\"data\":{\"Accounts\":[{\"PackageCode\":\"TCACA_code_009_0XmEQc2xOf\",\"CycleEndTime\":\"" + End(3) + "\",\"DeductionEndTime\":" + Valid(-2) + "},{\"PackageCode\":\"TCACA_code_009_0XmEQc2xOf\",\"CycleEndTime\":\"" + End(3) + "\",\"DeductionEndTime\":" + Valid(40) + "}]}}"),
                _ => (HttpStatusCode.NotFound, "{}")
            };
        });
        using var http = new HttpClient(handler);
        WorkBuddyUsage.Session? saved = null;
        var reading = await WorkBuddyUsage.ReadAsync(http, WorkBuddyUsage.China, new("old-token", "old-refresh", "uid-1", "www.workbuddy.cn"), s => saved = s, CancellationToken.None);
        async Task<string> Renewal(string refresh)
        {
            try { await WorkBuddyUsage.ReadAsync(http, WorkBuddyUsage.China, new("old-token", refresh, "uid-1", ""), _ => { }, CancellationToken.None); return "read"; }
            catch (WorkBuddyUsage.RejectedException) { return "rejected"; }
            catch (HttpRequestException ex) { return "failed " + (int?)ex.StatusCode; }
        }
        var validIntl = now.AddDays(25);
        using var intlHttp = new HttpClient(new Site(req => req.RequestUri!.AbsolutePath switch
        {
            "/billing/meter/get-user-resource-summary" => (HttpStatusCode.OK, """{"code":0,"data":{"Packages":[{"PackageCode":"TCACA_code_035_ArVxJcGDsm","CycleTotalCapacity":"100","CycleRemainCapacity":"60"},{"PackageCode":"TCACA_code_008_cfWoLwvjU4","CycleTotalCapacity":"300","CycleRemainCapacity":"300"}],"SubscriptionPackageName":"Free","CreditGroups":[{"Kind":"plan_base","CycleTotalCapacity":"100","CycleRemainCapacity":"60"},{"Kind":"benefit","CycleTotalCapacity":"300","CycleRemainCapacity":"300"}]}}"""),
            "/billing/meter/get-user-resource-free-packages" => (HttpStatusCode.OK, "{\"code\":0,\"data\":{\"Accounts\":[{\"PackageCode\":\"TCACA_code_035_ArVxJcGDsm\",\"CycleEndTime\":\"" + End(10) + "\",\"DeductionEndTime\":" + Valid(3000) + "},{\"PackageCode\":\"TCACA_code_008_cfWoLwvjU4\",\"CycleEndTime\":\"" + End(2) + "\",\"DeductionEndTime\":" + validIntl.ToUnixTimeMilliseconds() + "}]}}"),
            "/billing/meter/get-user-resource-paid-packages" => (HttpStatusCode.OK, """{"code":0,"data":{"Accounts":[]}}"""),
            _ => (HttpStatusCode.NotFound, "{}")
        }));
        var intlReading = await WorkBuddyUsage.ReadAsync(intlHttp, WorkBuddyUsage.International, new("token", "refresh", "uid", "www.workbuddy.ai"), _ => { }, CancellationToken.None);
        var started = new List<string>();
        using var signInHttp = new HttpClient(new Site(req => { started.Add(req.RequestUri!.Host + req.RequestUri.PathAndQuery); return (HttpStatusCode.OK, "{\"code\":0,\"data\":{\"state\":\"s1\",\"authUrl\":\"https://" + req.RequestUri.Host + "/login?platform=x&state=s1\"}}"); }));
        await WorkBuddyUsage.StartLoginAsync(signInHttp, WorkBuddyUsage.International, CancellationToken.None);
        await WorkBuddyUsage.StartLoginAsync(signInHttp, WorkBuddyUsage.China, CancellationToken.None);
        check("WorkBuddy renews 401 tokens, computes CST reset/pack expiry, rejects 401/403 only, and handles International cli login & package mapping",
            saved is { AccessToken: "new-token", RefreshToken: "new-refresh" }
            && reading.Metrics.Single(m => m.Label == "套餐积分").ResetAt is { } at && at.Offset == TimeSpan.FromHours(8) && at.ToString("yyyy-MM-dd HH:mm:ss") == cst.AddDays(18).ToString("yyyy-MM-dd") + " 00:00:00"
            && reading.Metrics.Single(m => m.Label == "购买积分") is { ResetAt: null } packs && packs.ExpiresAt == DateTimeOffset.FromUnixTimeMilliseconds(Valid(40))
            && await Renewal("bad-refresh") == "rejected" && await Renewal("forbidden-refresh") == "rejected" && await Renewal("bad-request-refresh") == "failed 400"
            && started.SequenceEqual(["www.workbuddy.ai/v2/plugin/auth/state?platform=cli", "www.workbuddy.cn/v2/plugin/auth/state?platform=brimdeck"])
            && intlReading.Metrics.Single(m => m.Label == "套餐积分") is { Total: 100, Used: 40, ResetAt: not null }
            && intlReading.Metrics.Single(m => m.Label == "奖励积分").ExpiresAt == DateTimeOffset.FromUnixTimeMilliseconds(validIntl.ToUnixTimeMilliseconds()));
    }

    private static async Task CheckKeptReadingAsync(string root, Action<string, bool> check)
    {
        var start = DateTimeOffset.Now; var clock = start; string mode = "ok";
        using var handler = new Site(req => mode switch
        {
            "down" => (HttpStatusCode.ServiceUnavailable, "{}"),
            "refused" => (HttpStatusCode.Unauthorized, """{"code":12153}"""),
            _ => req.RequestUri!.AbsolutePath == "/billing/meter/get-user-resource-summary" ? (HttpStatusCode.OK, TrialSummary) : (HttpStatusCode.OK, """{"code":0,"data":{"Accounts":[]}}""")
        });
        using var http = new HttpClient(handler);
        var secrets = new Secrets();
        void SignIn(string uid) => secrets.Write(WorkBuddyUsage.China.SessionKey, new WorkBuddyUsage.Session("token", "refresh", uid, "www.workbuddy.cn").Serialize());
        SignIn("uid-1");
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.WorkBuddy }] }; settings.Normalize();
        using var service = new UsageService(new Desktop(), new DataLocations("", "", "", "", "") { WorkBuddyHome = Path.Combine(root, "no-workbuddy") }, http, () => clock, secrets);
        async Task<ProviderSnapshot> Read() => (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.WorkBuddy);

        var live = await Read();
        clock = start.AddMinutes(5); mode = "down"; var down = await Read();
        mode = "refused"; var refused = await Read();
        clock = start.AddHours(25); mode = "down"; var tooOld = await Read();
        clock = start.AddMinutes(10); mode = "ok"; await Read();
        SignIn("uid-2"); mode = "down"; var otherAcct = await Read();
        SignIn("uid-1"); mode = "ok"; await Read(); service.DisconnectWorkBuddy(ProviderId.WorkBuddy);
        SignIn("uid-1"); mode = "down"; var afterSignOut = await Read();
        using var next = new UsageService(new Desktop(), new DataLocations("", "", "", "", "") { WorkBuddyHome = Path.Combine(root, "no-workbuddy") }, http, () => clock, secrets);
        next.RestoreLastReadings([new ProviderSnapshot(ProviderId.WorkBuddy) { Metrics = live.Metrics, Plan = "体验版", QuotaTime = start, LastSeenAt = start, IsStale = true }]);
        var restored = (await next.RefreshAsync(settings)).Single(s => s.Id == ProviderId.WorkBuddy);
        check("WorkBuddy keeps stale reading on 503/401/restart, expires >24h, and clears on account switch or disconnect",
            live is { LiveQuota: true, IsStale: false, Metrics.Count: 2 }
            && down is { LiveQuota: true, IsStale: true, Metrics.Count: 2 } && down.QuotaTime == start
            && refused is { IsStale: true, Metrics.Count: 2 } && refused.StatusLabel == Loc.T("登录已失效", "Sign-in expired")
            && !tooOld.LiveQuota && tooOld.Metrics.Count == 0
            && !otherAcct.LiveQuota && !afterSignOut.LiveQuota
            && restored is { LiveQuota: true, IsStale: true, LastSeenAt: null, Metrics.Count: 2 } && restored.QuotaTime == start);
    }

    private sealed class Secrets : IProviderSecrets
    {
        private readonly Dictionary<Guid, string> _values = [];
        public string Read(Guid instanceId) => _values.TryGetValue(instanceId, out var value) ? value : "";
        public void Write(Guid instanceId, string secret) => _values[instanceId] = secret;
        public void Delete(Guid instanceId) => _values.Remove(instanceId);
    }
    private sealed class Site(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { var (s, b) = answer(request); return Task.FromResult(new HttpResponseMessage(s) { Content = new StringContent(b, System.Text.Encoding.UTF8, "application/json") }); }
    }
    private sealed class Desktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
    }
}
