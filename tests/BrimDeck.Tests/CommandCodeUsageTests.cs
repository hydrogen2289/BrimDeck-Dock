using System.Net;
using System.Text.Json;
using BrimDeck.Core;

static class CommandCodeUsageTests
{
    private const string CreditsJson = """
        {"credits":{"belowThreshold":false,"creditThreshold":0,"monthlyCredits":9.990768172,"purchasedCredits":0,"freeCredits":0},
         "windowLimits":{"limited":true,"exceeded":null,"fiveHour":{"used":0.75,"cap":3,"exceeded":false,"resetAt":1794578904986},
                         "weekly":{"used":0.009231828,"cap":6,"exceeded":false,"resetAt":1795165704986}}}
        """;
    private const string SubscriptionJson = """
        {"success":true,"data":{"status":"active","orgId":null,"currentPeriodStart":"2026-11-13T08:47:14.000Z","currentPeriodEnd":"2026-12-13T08:47:14.000Z","planId":"individual-go-v1"}}
        """;
    private const string SummaryJson = """{"totalCount":6,"totalCost":0.009231828,"totalCredits":0.009231828,"totalMonthlyCredits":0.009231828}""";
    private static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }

    public static async Task Run(string root, Action<string, bool> check)
    {
        // auth.json key reading.
        var home = Path.Combine(root, "commandcode-key"); Directory.CreateDirectory(home);
        bool missing = CommandCodeUsage.ReadKey(home) is null;
        File.WriteAllText(Path.Combine(home, "auth.json"), """{"apiKey":" user_fixture "}""");
        bool valid = CommandCodeUsage.ReadKey(home) == "user_fixture";
        File.WriteAllText(Path.Combine(home, "auth.json"), "{bad");
        bool corrupt = CommandCodeUsage.ReadKey(home) is null;
        File.WriteAllText(Path.Combine(home, "auth.json"), """{"apiKey":""}""");
        check("Command Code ReadKey trims valid keys and rejects missing, corrupt, or empty auth.json",
            missing && valid && corrupt && CommandCodeUsage.ReadKey(home) is null);

        // Session JSONL records & local cached model catalog pricing.
        var recHome = Path.Combine(root, "commandcode-records");
        var project = Path.Combine(recHome, "projects", "d-projects-brim-deck"); Directory.CreateDirectory(project);
        var now = DateTimeOffset.Now; var time = now.AddMinutes(-1).ToString("O");
        string Reply(string id, string messageId, long input, long output, long read, long write, long hour, double? cost) => JsonSerializer.Serialize(new
        {
            type = "message", id, timestamp = time,
            message = new { role = "assistant", content = new[] { new { type = "text", text = "hi" } }, meta = new { source = "model", messageId } },
            usage = new Dictionary<string, object?> { ["inputTokens"] = input, ["outputTokens"] = output, ["cacheReadTokens"] = read, ["cacheWriteTokens"] = write, ["cacheWriteTokens1h"] = hour == 0 ? null : hour, ["costUsd"] = cost },
            model = "deepseek/deepseek-v4.1-flash"
        });
        File.WriteAllText(Path.Combine(project, "s1.jsonl"), Reply("a1", "m1", 21204, 28, 4096, 0, 0, 0.002595288) + "\n" + Reply("a2", "m2", 10000, 100, 2000, 3000, 1000, null) + "\n");
        File.WriteAllText(Path.Combine(project, "s2.jsonl"), Reply("b1", "m1", 21204, 28, 4096, 0, 0, 0.002595288) + "\n");
        var data = new LogReader().Read(ProviderId.CommandCode, recHome, now);
        check("Command Code deduplicates forks, subtracts cache from input, separates 1h cache writes, and preserves reported cost",
            data.UsageAvailable && data.Entries.Count == 2
            && data.Entries.Single(e => e.Key == "cmd:m1") is { Input: 17108, CacheRead: 4096, Output: 28, Total: 21232, ReportedCostUsd: 0.002595288m, Model: "deepseek/deepseek-v4.1-flash" }
            && data.Entries.Single(e => e.Key == "cmd:m2") is { Input: 5000, CacheRead: 2000, CacheWrite: 2000, CacheWriteHour: 1000, ReportedCostUsd: null });

        var priceHome = Path.Combine(root, "commandcode-prices");
        var catFolder = Path.Combine(priceHome, "cache", "model-catalog", "v1"); Directory.CreateDirectory(catFolder);
        File.WriteAllText(Path.Combine(catFolder, "catalog-a.json"), """
            {"fetchedAt":1794571510081,"body":{"data":[
             {"id":"deepseek/deepseek-v4.1-flash","aliases":[],"pricing":{"cacheReadCost":0.003,"inputCost":0.15,"outputCost":0.6}},
             {"id":"claude-sonnet-4-6","aliases":["claude-sonnet-4-20250514"],"pricing":{"cacheReadCost":0.3,"cacheWrite1hCost":6,"cacheWriteCost":3.75,"inputCost":3,"outputCost":15}},
             {"id":"Qwen/Qwen3.7-Flash","aliases":[],"pricing":{"cacheReadCost":0.006,"cacheWriteCost":0.038,"inputCost":0.03,"outputCost":0.13,"contextTiers":[
               {"maxContext":32000,"rates":{"cacheReadCost":0.006,"cacheWriteCost":0.038,"inputCost":0.03,"outputCost":0.13}},
               {"maxContext":256000,"rates":{"cacheReadCost":0.02,"cacheWriteCost":0.125,"inputCost":0.1,"outputCost":0.4}},
               {"rates":{"cacheReadCost":0.04,"cacheWriteCost":0.25,"inputCost":0.2,"outputCost":0.8}}]}},
             {"id":"minimax/minimax-m3-free","aliases":[]}]}}
            """);
        File.WriteAllText(Path.Combine(catFolder, "catalog-old.json"), """{"fetchedAt":1700000000000,"body":{"data":[{"id":"deepseek/deepseek-v4.1-flash","pricing":{"inputCost":1,"outputCost":1}}]}}""");
        File.WriteAllText(Path.Combine(catFolder, "catalog-bad.json"), "{bad");
        var prices = CommandCodeUsage.ReadPrices(priceHome);
        check("Command Code ReadPrices picks newest catalog, maps aliases/case, parses context tiers, and skips unpriced models",
            prices["deepseek/deepseek-v4.1-flash"].Prices == new TokenPrices(0.15m / 1_000_000, 0.6m / 1_000_000, 0.003m / 1_000_000, null, null)
            && ReferenceEquals(prices.GetValueOrDefault("claude-sonnet-4-20250514"), prices.GetValueOrDefault("CLAUDE-SONNET-4-6"))
            && prices["Qwen/Qwen3.7-Flash"].Tiers.Select(t => t.MinimumPromptTokens).SequenceEqual([0L, 32001L, 256001L])
            && !prices.ContainsKey("minimax/minimax-m3-free") && prices.Count == 4);

        // Quota parsing.
        var reading = CommandCodeUsage.Parse(Json(CreditsJson), Json(SubscriptionJson), Json(SummaryJson));
        var spent = CommandCodeUsage.Parse(Json(CreditsJson.Replace("\"purchasedCredits\":0", "\"purchasedCredits\":12.5").Replace("\"freeCredits\":0", "\"freeCredits\":2.5").Replace("\"exceeded\":false,\"resetAt\":1794578904986", "\"exceeded\":true,\"resetAt\":1794578904986")), Json(SubscriptionJson), default);
        var payAsYouGo = CommandCodeUsage.Parse(Json("""{"credits":{"monthlyCredits":0,"purchasedCredits":0,"freeCredits":0},"windowLimits":{"limited":false}}"""), Json("""{"data":{"status":"canceled","planId":"individual-provider"}}"""), Json("""{"totalMonthlyCredits":0}"""));
        bool badRejected; try { CommandCodeUsage.Parse(Json("{}"), default, default); badRejected = false; } catch (InvalidDataException) { badRejected = true; }
        check("Command Code parses 5h/weekly/monthly windows, plan names, extra credits, exceeded warning, canceled plan, and rejects missing credits",
            reading.Metrics.Select(m => m.Window).SequenceEqual(new int?[] { 300, 10080, null }) && reading.Metrics[0].Percent == 25
            && Math.Abs(reading.Metrics[2].Percent!.Value - 0.09231828) < 1e-6 && reading.Plan == "Go" && CommandCodeUsage.PlanName("teams-pro") == "Teams Pro"
            && spent.Metrics.Single(m => m.Id == "monthly") is { Kind: MetricKind.Balance, Amount: 9.990768172m }
            && spent.Metrics.Single(m => m.Id == "extra") is { Kind: MetricKind.Balance, Amount: 15m } && spent.Warnings.Count == 1
            && payAsYouGo.Metrics.Single() is { Id: "extra", Amount: 0m } && payAsYouGo.Plan == "" && badRejected);

        // Service & manual CommandCodeApi.
        var svcHome = Path.Combine(root, "commandcode-service"); Directory.CreateDirectory(svcHome);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.CommandCode, UsageSource = ProviderId.CommandCode }] }; settings.Normalize();
        async Task<(ProviderSnapshot Snapshot, Api Handler)> Refresh(Api h)
        {
            using var http = new HttpClient(h);
            using var service = new UsageService(new Desktop(), new DataLocations("", "", "", "", "") { CommandCodeHome = svcHome }, http, () => now);
            return ((await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.CommandCode), h);
        }
        var (unsigned, h0) = await Refresh(new Api("user_fixture"));
        File.WriteAllText(Path.Combine(svcHome, "auth.json"), """{"apiKey":"user_fixture"}""");
        Directory.CreateDirectory(Path.Combine(svcHome, "cache", "model-catalog", "v1"));
        File.WriteAllText(Path.Combine(svcHome, "cache", "model-catalog", "v1", "catalog-1.json"),
            """{"fetchedAt":1794571510081,"body":{"data":[{"id":"z-ai/glm-5.3-flash","pricing":{"cacheReadCost":0.03,"inputCost":0.15,"outputCost":0.5}}]}}""");
        var (live, h1) = await Refresh(new Api("user_fixture"));
        var (_, hTeam) = await Refresh(new Api("user_fixture", organization: "org_1"));
        var (refused, _) = await Refresh(new Api("user_other"));
        var (noPlan, _) = await Refresh(new Api("user_fixture", subscriptionStatus: HttpStatusCode.InternalServerError));
        check("Command Code service passes ListedPrices, reads personal/team endpoints with Bearer auth, and handles 401 & plan errors",
            h0.Paths.Count == 0 && unsigned.ListedPrices is null
            && live is { LiveQuota: true, Plan: "Go", Scope: "account" } && live.ListedPrices?.ContainsKey("z-ai/glm-5.3-flash") == true
            && h1.Hosts.All(host => host == "api.commandcode.ai") && h1.Paths.Last() == "/alpha/usage/summary?since=2026-11-13T08%3A47%3A14.000Z"
            && hTeam.Paths.Skip(1).All(p => p.Contains("orgId=org_1"))
            && refused.StatusLabel == Loc.T("登录已失效", "Sign-in expired")
            && noPlan.LiveQuota && noPlan.Plan == "" && noPlan.Metrics.Count == 3);

        var entry = new AppEntry { QuotaSource = ProviderId.CommandCodeApi, SecretRevision = Guid.NewGuid() };
        var secrets = new Secrets(); secrets.Write(entry.InstanceId, "user_typed");
        using var apiHttp = new HttpClient(new Api("user_typed"));
        using var providers = new ConfiguredProviders(secrets, apiHttp, () => now);
        var apiOk = (await providers.TestAsync(entry)).Snapshot;
        secrets.Write(entry.InstanceId, "user_wrong");
        var apiBad = (await providers.TestAsync(entry)).Snapshot;
        check("Manual Command Code API key reads quota and redacts rejected keys",
            apiOk is { LiveQuota: true, Plan: "Go", Metrics.Count: 3 }
            && apiBad is { LiveQuota: false, StatusLabel: "密钥无效" } && !apiBad.Status.Contains("user_wrong"));
    }

    sealed class Api(string key, string? organization = null, HttpStatusCode subscriptionStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public readonly List<string> Paths = [], Hosts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Paths) { Paths.Add(request.RequestUri!.PathAndQuery); Hosts.Add(request.RequestUri.Host); }
            if (request.Headers.Authorization?.ToString() != "Bearer " + key)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":"Unauthorized"}""") });
            var (status, body) = request.RequestUri.AbsolutePath switch
            {
                "/alpha/whoami" => (HttpStatusCode.OK, organization is null ? """{"success":true,"user":{"id":"u"},"org":null}""" : $$$"""{"success":true,"user":{"id":"u"},"org":{"id":"{{{organization}}}"}}"""),
                "/alpha/billing/credits" => (HttpStatusCode.OK, CreditsJson),
                "/alpha/billing/subscriptions" => (subscriptionStatus, SubscriptionJson),
                "/alpha/usage/summary" => (HttpStatusCode.OK, SummaryJson),
                _ => (HttpStatusCode.NotFound, "{}")
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
    sealed class Desktop : IDesktopSources
    {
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
