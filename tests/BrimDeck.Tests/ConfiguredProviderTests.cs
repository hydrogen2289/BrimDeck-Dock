using System.Net;
using System.Text.Json;
using BrimDeck.Core;

internal static class ConfiguredProviderTests
{
    private static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
    public static async Task Run(Action<string, bool> check)
    {
        // MetricParser & Claude scoped limits & NormalizeSite / Money formatting.
        var metrics = MetricParser.Parse(Json("""{"metrics":[{"kind":"balance","label":"余额","amount":75,"total":100,"currency":"CNY"},{"kind":"balance","label":"钱包","amount":0,"currency":"USD"},{"kind":"spend","label":"消费","amount":0,"unlimited":true},{"kind":"count","label":"MCP","used":1860,"total":2000,"unit":"次"}]}""")).Metrics;
        var partial = MetricParser.Parse(Json("""{"metrics":[{"kind":"percent","label":"有效","percent":0},{"kind":"percent","label":"缺失"}]}"""));
        var texts = MetricParser.Parse(Json("""[{"title":"5 小时","percent":35,"value":"$12.50","suffix":"已用","note":"无上限","resetAt":"2 时 13 分后"},{"title":"余额","percent":null,"value":"","suffix":"可用"},{"percent":10},{"title":"每周","value":12},{"title":"每月","percent":101}]"""));
        var planned = MetricParser.Parse(Json("""{"plan":" Google AI Pro ","items":[{"title":"Gemini Weekly","percent":28.6},{"percent":5}]}"""));
        var unplanned = MetricParser.Parse(Json("""{"plan":null,"items":[{"title":"Week"}]}"""));
        static string Failure(string json) { try { MetricParser.Parse(Json(json)); return ""; } catch (InvalidDataException ex) { return ex.Message; } }
        check("MetricParser parses balance/spend/count/custom arrays, keeps zero, and reports invalid items",
            metrics[0].UsedPercent == 25 && (metrics[0] with { Amount = 150 }).UsedPercent == -50 && metrics[1].UsedPercent == 100
            && metrics[2] is { Unlimited: true, UsedPercent: null } && metrics[3].UsedPercent == 93
            && partial.Metrics.Single().Percent == 0 && partial.Warnings.Single().Contains("metrics[1].percent")
            && texts.Metrics.Count == 2 && texts.Metrics[0] is { Kind: MetricKind.Text, UsedPercent: 35, ValueText: "$12.50" } && texts.Metrics[1] is { UsedPercent: null, ValueText: "", ValueSuffix: "" }
            && texts.Warnings.Count == 3 && Failure("[]") != "" && Failure("""{"title":"x"}""").Contains("fetchUsage"));
        check("Custom scripts may return { plan, items }: the plan is trimmed, items are read like the array, and a non-string plan is refused",
            texts.Plan == "" && planned.Plan == "Google AI Pro" && planned.Metrics.Single() is { Kind: MetricKind.Text, Label: "Gemini Weekly" } && planned.Warnings.Count == 1
            && unplanned is { Plan: "" } && unplanned.Metrics.Count == 1
            && Failure("""{"plan":3,"items":[{"title":"x"}]}""").Contains("plan") && Failure("""{"plan":"Pro","items":[]}""") != "");

        var claude = QuotaParser.Claude(Json("""{"five_hour":{"utilization":45},"seven_day":{"utilization":9},"seven_day_opus":null,"limits":[{"kind":"weekly_all","group":"weekly","percent":9},{"kind":"weekly_scoped","group":"weekly","percent":18,"resets_at":"2026-09-25T10:00:00Z","scope":{"model":{"display_name":"Fable"}}}]}"""));
        var blank = new AppEntry { QuotaSource = ProviderId.Custom, Script = " " }; blank.Normalize();
        check("Claude scoped limits, custom script default template, site normalization, and negative money sign work",
            claude.Count == 3 && claude[2] is { UsedPercent: 18, Minutes: 10080, ResetAt: not null }
            && QuotaParser.Claude(Json("""{"five_hour":{"utilization":0},"seven_day":{"utilization":0},"limits":[]}""")).Count == 2
            && blank.Script == ProviderScripts.Example
            && ProviderCatalog.NormalizeSite(" https://example.test/deploy/v1/// ") == "https://example.test/deploy"
            && ProviderCatalog.NormalizeSite("https://example.test/deploy/dashboard/models?x=1") == "https://example.test/deploy"
            && UsageMetric.Money(-0.05m, "USD") == "−$0.05");

        var now = DateTimeOffset.Parse("2026-09-20T12:00:00Z");
        var entry = new AppEntry { QuotaSource = ProviderId.NewApi, Site = "https://example.test/deploy", SecretRevision = Guid.NewGuid() };
        var secrets = new MemorySecrets(); secrets.Write(entry.InstanceId, "fixture-key-a");
        var copy = entry.Copy(); copy.InstanceId = Guid.NewGuid(); secrets.Write(copy.InstanceId, "fixture-key-a");
        using var handler = new Handler(); using var http = new HttpClient(handler);
        using var providers = new ConfiguredProviders(secrets, http, () => now);
        handler.Respond = request => request.RequestUri!.AbsolutePath.EndsWith("/status")
            ? Reply("""{"success":true,"data":{"quota_per_unit":500000,"display_in_currency":true,"quota_display_type":"USD"}}""")
            : Reply("""{"code":true,"data":{"total_granted":9000000,"total_used":2800000,"total_available":6200000,"unlimited_quota":false,"expires_at":1800000000}}""");
        var snapshots = await providers.RefreshAsync([entry, copy], default);
        check("Identical connections deduplicate requests, keep /status unauthenticated, and read New API currency/amounts",
            snapshots.Count == 1 && handler.Calls.Count == 5 && snapshots[0].Configurations.Contains(copy.ConfigurationKey)
            && snapshots[0].LiveQuota && snapshots[0].Metrics.Single() is { Amount: 12.4m, Total: 18m, Currency: "USD", ExpiresAt: not null }
            && handler.Calls.Single(c => c.Path.EndsWith("/status")).Authorization is null
            && handler.Calls.Single(c => c.Path.EndsWith("/usage/token/")).Authorization == "Bearer fixture-key-a");

        // URL HTTPS policy and per-row AllowHttp opt-in (for both sites and scripts).
        static bool Accepted(string url, bool allowHttp = false) { try { ProviderCatalog.ValidateUrl(url, allowHttp); return true; } catch (InvalidDataException) { return false; } }
        var plainEntry = new AppEntry { QuotaSource = ProviderId.NewApi, Site = "http://example.test/deploy", SecretRevision = Guid.NewGuid() };
        secrets.Write(plainEntry.InstanceId, "fixture-key-a");
        int before = handler.Calls.Count;
        var plain = await providers.TestAsync(plainEntry);
        var plainScript = new AppEntry { QuotaSource = ProviderId.Custom, Script = """async function fetchUsage(ctx) { await ctx.http.get("http://example.test/usage"); return [{ title: "x", percent: 1 }]; }""" };
        var scriptedPlain = await providers.TestAsync(plainScript);
        bool blockedBeforeOptIn = handler.Calls.Count == before && plain.Snapshot.StatusLabel == "需要 HTTPS" && scriptedPlain.Snapshot.Status.Contains("HTTPS");
        var lanEntry = new AppEntry { QuotaSource = ProviderId.NewApi, Site = "http://192.168.1.20:3000", SecretRevision = Guid.NewGuid(), AllowHttp = true };
        secrets.Write(lanEntry.InstanceId, "fixture-key-a");
        var lan = await providers.TestAsync(lanEntry);
        var lanScript = new AppEntry { QuotaSource = ProviderId.Custom, AllowHttp = true, Script = plainScript.Script };
        var lanScripted = await providers.TestAsync(lanScript);
        var strict = lanEntry.Copy(); strict.AllowHttp = false;
        check("HTTPS is enforced by default while per-row AllowHttp enables LAN HTTP for sites and scripts with separate cache keys",
            Accepted("https://example.test/deploy") && Accepted("http://127.0.0.1:8080/api") && !Accepted("http://192.168.1.20:3000")
            && Accepted("http://192.168.1.20:3000", true) && !Accepted("http://user:pass@192.168.1.20", true) && !Accepted("http://192.168.1.20/#x", true)
            && blockedBeforeOptIn && lan.Snapshot.LiveQuota && lanScripted.Snapshot.LiveQuota
            && strict.ConfigurationKey != lanEntry.ConfigurationKey && ProviderCatalog.RequestKey(strict, "k") != ProviderCatalog.RequestKey(lanEntry, "k")
            && !JsonSerializer.Deserialize<DeckSettings>("""{"Apps":[{"QuotaSource":"newapi","Site":"http://192.168.1.20"}]}""")!.Apps.Single().AllowHttp);

        // Secret rotation isolates snapshots and requests.
        copy.SecretRevision = Guid.NewGuid(); secrets.Write(copy.InstanceId, "fixture-key-b");
        bool oldHidden = DashboardUsage.Quota(copy, snapshots).Metrics.Count == 0;
        handler.Calls.Clear(); await providers.RefreshAsync([entry, copy], default);
        check("Replacing credentials hides stale snapshots and fetches independently", oldHidden && handler.Calls.Count == 10);

        // Retry-After & clock step-back regressions (delta, mid-request clock back, site Date header, >7d cap).
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}"), Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(180)) } };
        var stale = await providers.TestAsync(entry);
        int calls = handler.Calls.Count; now = now.AddSeconds(60); await providers.TestAsync(entry);
        bool heldNormal = handler.Calls.Count == calls;
        var setBack = now; now = now.AddHours(-8); await providers.TestAsync(entry);
        bool heldBack = handler.Calls.Count == calls;
        now = now.AddSeconds(181); await providers.TestAsync(entry);
        bool releasedAfterBack = handler.Calls.Count > calls;
        handler.Respond = _ => { now = now.AddHours(-8); return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}"), Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(180)) } }; };
        now = now.AddSeconds(181); await providers.TestAsync(entry); int midCalls = handler.Calls.Count;
        now = now.AddSeconds(60); await providers.TestAsync(entry); bool heldMid = handler.Calls.Count == midCalls;
        now = now.AddSeconds(121);
        TimeSpan siteAhead = TimeSpan.FromHours(8), dateIn = TimeSpan.FromSeconds(180);
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}"), Headers = { Date = now + siteAhead, RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now + siteAhead + dateIn) } };
        await providers.TestAsync(entry); int aheadCalls = handler.Calls.Count;
        now = now.AddSeconds(60); await providers.TestAsync(entry); bool heldAhead = handler.Calls.Count == aheadCalls;
        now = now.AddSeconds(121);
        siteAhead = TimeSpan.Zero; dateIn = TimeSpan.FromDays(30);
        await providers.TestAsync(entry); int farCalls = handler.Calls.Count;
        now = now.AddSeconds(30); await providers.TestAsync(entry); bool heldFar = handler.Calls.Count == farCalls;
        now = now.AddSeconds(31); await providers.TestAsync(entry);
        check("429 preserves stale amounts and Retry-After honors clock step-back, site Date header, and absurd-date cap",
            stale.Snapshot.IsStale && !stale.Snapshot.LiveQuota && stale.Snapshot.Metrics[0].Amount == 12.4m
            && heldNormal && heldBack && releasedAfterBack && heldMid && heldAhead && aheadCalls > midCalls && heldFar && handler.Calls.Count > farCalls);
        now = setBack.AddSeconds(121);

        // New API unlimited & raw-unit modes.
        handler.Respond = req => req.RequestUri!.AbsolutePath.EndsWith("/status")
            ? Reply("""{"success":true,"data":{"quota_per_unit":500000,"quota_display_type":"CNY","usd_exchange_rate":7}}""")
            : Reply("""{"code":true,"data":{"total_used":500000,"unlimited_quota":true}}""");
        var unlimited = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = req => req.RequestUri!.AbsolutePath.EndsWith("/status")
            ? Reply("""{"success":true,"data":{"display_in_currency":false}}""")
            : Reply("""{"code":true,"data":{"total_used":0,"total_available":0,"total_granted":0,"unlimited_quota":false}}""");
        var zero = (await providers.TestAsync(entry)).Snapshot;
        check("New API supports unlimited station-currency spend and raw token-unit zero balances",
            unlimited.Metrics.Single() is { Kind: MetricKind.Spend, Amount: 7, Currency: "CNY", Unlimited: true, UsedPercent: null }
            && zero.Metrics.Single() is { Amount: 0, Total: 0, Currency: "", UsedPercent: 100 });

        // Sub2API modes.
        entry.QuotaSource = ProviderId.Sub2Api;
        handler.Respond = _ => Reply("""{"mode":"quota_limited","isValid":true,"quota":{"limit":20,"remaining":12.4,"used":7.6,"unit":"USD"},"rate_limits":[{"window":"5h","limit":10,"used":2,"reset_at":"2026-09-20T20:00:00Z"},{"window":"7d","limit":100,"used":40}],"expires_at":"2026-10-20T00:00:00Z"}""");
        var sub = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Reply("""{"mode":"unrestricted","isValid":true,"balance":0,"unit":"USD","planName":"钱包余额"}""");
        var wallet = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Reply("""{"mode":"unrestricted","isValid":true,"planName":"套餐A","subscription":{"daily_limit_usd":10,"daily_usage_usd":3,"weekly_limit_usd":100,"weekly_usage_usd":25,"weekly_window_start":"2026-09-19T00:00:00Z","monthly_limit_usd":null,"expires_at":"2026-10-20T00:00:00Z"}}""");
        var plan = (await providers.TestAsync(entry)).Snapshot;
        check("Sub2API parses quota-limited windows, empty account wallet, and subscription windows without conflating expiry",
            sub.Metrics.Count == 3 && sub.Metrics[0] is { Percent: 20, Window: 300 } && sub.Metrics[2] is { Amount: 12.4m, Total: 20, ResetAt: null, ExpiresAt: not null }
            && wallet.Scope == "account" && wallet.Metrics[0] is { Amount: 0, Total: null, UsedPercent: 100 }
            && plan.Scope == "plan" && plan.Metrics.Count == 2 && plan.Metrics[0].ResetAt is null && plan.Metrics[1].ResetAt == DateTimeOffset.Parse("2026-09-26T00:00:00Z"));

        // GLM China & Global (Z.ai).
        entry.QuotaSource = ProviderId.GlmChina; entry.Site = "";
        long At(double hours) => now.AddHours(hours).ToUnixTimeMilliseconds();
        string host = "";
        HttpResponseMessage Glm(string limits, string level = "lite") => Reply($$$"""{"code":200,"msg":"操作成功","success":true,"data":{"limits":[{{{limits}}}],"level":"{{{level}}}"}}""");
        handler.Respond = req => { host = req.RequestUri!.Host; return Glm($$$"""{"type":"TOKENS_LIMIT","unit":6,"number":7,"percentage":40,"nextResetTime":{{{At(2)}}}},{"type":"TOKENS_LIMIT","unit":3,"number":5,"percentage":15,"nextResetTime":{{{At(4)}}}},{"type":"TIME_LIMIT","unit":5,"number":1,"usage":1000,"currentValue":10}""", "pro"); };
        var weekly = (await providers.TestAsync(entry)).Snapshot;
        bool rawAuth = handler.Calls.Last().Authorization == "fixture-key-a" && host == "open.bigmodel.cn";
        handler.Respond = _ => Glm($$$"""{"type":"CREDIT_LIMIT","unit":3,"number":5,"usage":2000,"currentValue":71,"remaining":1929,"percentage":3,"nextResetTime":{{{At(9)}}}},{"type":"CREDIT_LIMIT","unit":6,"number":1,"usage":10000,"currentValue":500,"percentage":5,"nextResetTime":{{{At(100)}}}}""");
        var credits = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Glm("", "pro");
        var team = (await providers.TestAsync(entry)).Snapshot;
        entry.QuotaSource = ProviderId.GlmGlobal;
        handler.Respond = req => { host = req.RequestUri!.Host; return Glm("""{"type":"TOKENS_LIMIT","unit":3,"number":5,"percentage":20}""", "max"); };
        var global = (await providers.TestAsync(entry)).Snapshot;
        check("GLM China and Z.ai Global use raw Authorization, identify weekly/credit/tool limits, drop beyond-window resets, and explain empty team plans",
            rawAuth && weekly.Plan == "Pro" && weekly.Metrics.Single(m => m.Window == 10080).Percent == 40 && weekly.Metrics.Single(m => m.Id == "tools") is { Kind: MetricKind.Count, Used: 10, Total: 1000 }
            && credits.Metrics[0] is { Kind: MetricKind.Count, Window: 300, Used: 71, Total: 2000, ResetAt: null } && credits.Metrics[1].ResetAt is not null
            && !team.LiveQuota && !team.Status.StartsWith("HTTP")
            && host == "api.z.ai" && global.Plan == "Max" && global.Metrics.Single() is { Window: 300, Percent: 20 });

        // DeepSeek API.
        entry.QuotaSource = ProviderId.DeepSeek;
        handler.Respond = req => { host = req.RequestUri!.Host; return Reply("""{"is_available":false,"balance_infos":[{"currency":"USD","total_balance":"0.00","granted_balance":"0.00","topped_up_balance":"0.00"}]}"""); };
        var deepseek = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"message":"Authentication Fails"}}""") };
        var dsRejected = (await providers.TestAsync(entry)).Snapshot;
        check("DeepSeek reads balance with Bearer auth, warns when unavailable, and reports rejected keys",
            host == "api.deepseek.com" && deepseek.Scope == "account" && deepseek.Metrics[0] is { Currency: "USD", UsedPercent: 100 } && deepseek.Status.Contains("余额不足")
            && !dsRejected.LiveQuota && dsRejected.StatusLabel == "密钥无效");

        // Kimi Code API (.com -> .ai fallback, /me failure, empty plan, stale 502, 401 redaction).
        entry.QuotaSource = ProviderId.KimiApi;
        var hosts = new List<string>();
        HttpResponseMessage Rejected() => new(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":"unauthorized"}""") };
        HttpResponseMessage KimiReply(HttpRequestMessage req, string me) => req.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal) ? Reply(me)
            : Reply("""{"usages":{"limit_5h":{"used_ratio":0.25,"reset_time":"2026-09-20T15:00:00Z"},"limit_7d":{"used_ratio":0.5},"limit_month_total":{"used_ratio":0.1}},"boosterWallet":{"balance":{"type":"BOOSTER","amount":"500000000","amountLeft":"200000000"}}}""");
        handler.Respond = req => { lock (hosts) hosts.Add(req.RequestUri!.Host); return req.RequestUri!.Host == "api.kimi.com" ? Rejected() : KimiReply(req, """{"user_level_name":"Vivace","region":"REGION_GLOBAL"}"""); };
        var kimiAi = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("") };
        var kimiStale = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Reply("""{"usages":{}}""");
        var kimiNone = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Rejected();
        var kimiInvalid = (await providers.TestAsync(entry)).Snapshot;
        check("Kimi Code API falls back from .com to .ai, keeps stale quota on 502, detects missing plan, and redacts rejected keys",
            hosts.SequenceEqual(["api.kimi.com", "api.kimi.ai", "api.kimi.ai"]) && kimiAi is { LiveQuota: true, Plan: "Vivace", Scope: "plan" } && kimiAi.Metrics.Last() is { Kind: MetricKind.Balance, Currency: "USD" }
            && kimiStale is { LiveQuota: false, IsStale: true, Metrics.Count: 4 }
            && !kimiNone.LiveQuota && kimiNone.Status.Contains("Kimi Code")
            && kimiInvalid is { LiveQuota: false, StatusLabel: "密钥无效" } && !kimiInvalid.Status.Contains("fixture-key"));

        // Kimi Open Platform (.cn -> .ai fallback, balances, empty balance warning, 401 redaction, unrecognized body).
        entry.QuotaSource = ProviderId.KimiPlatform;
        hosts.Clear();
        handler.Respond = req => { lock (hosts) hosts.Add(req.RequestUri!.Host); return Reply("""{"code":0,"data":{"available_balance":49.58894,"voucher_balance":46.58893,"cash_balance":3.00001},"status":true}"""); };
        var platCn = (await providers.TestAsync(entry)).Snapshot;
        hosts.Clear();
        handler.Respond = req => { lock (hosts) hosts.Add(req.RequestUri!.Host); return req.RequestUri!.Host == "api.moonshot.cn" ? Rejected() : Reply("""{"code":0,"data":{"available_balance":0,"voucher_balance":0,"cash_balance":-1.5},"status":true}"""); };
        var platAi = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Rejected();
        var platBad = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Reply("""{"code":1,"data":{}}""");
        var platOdd = (await providers.TestAsync(entry)).Snapshot;
        check("Kimi Open Platform reads CNY/.ai USD balances, warns on empty, redacts 401, and rejects missing available_balance",
            platCn is { LiveQuota: true, Scope: "account" } && platCn.Metrics.Select(m => m.Amount).SequenceEqual([49.58894m, 3.00001m, 46.58893m]) && platCn.Metrics.All(m => m.Currency == "CNY")
            && hosts.SequenceEqual(["api.moonshot.cn", "api.moonshot.ai"]) && platAi.Metrics.All(m => m.Currency == "USD") && platAi.Status.Contains("余额不足")
            && platBad.StatusLabel == "密钥无效" && !platBad.Status.Contains("fixture-key") && !platOdd.LiveQuota);

        // OpenCode Go.
        entry.QuotaSource = ProviderId.OpenCodeGo;
        string agent = "";
        HttpResponseMessage GoReply(HttpRequestMessage req, Func<HttpResponseMessage> ans) { agent = req.Headers.UserAgent.ToString(); return req.RequestUri!.AbsoluteUri == "https://opencode.ai/zen/go/v1/usage" ? ans() : new(HttpStatusCode.NotFound); }
        handler.Respond = req => GoReply(req, () => Reply("""{"usage":{"rolling":{"status":"rate-limited","percent":100,"resetsAt":"2026-09-20T15:00:00.000Z"},"weekly":{"percent":30},"monthly":{"percent":10}}}"""));
        var go = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = req => GoReply(req, () => new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"type":"error","error":{"type":"AuthError","message":"No subscription"}}""") });
        var noGo = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = req => GoReply(req, () => new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"cloudflare_error":true,"error_code":1010}""") });
        var cfBlocked = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = req => GoReply(req, () => Rejected());
        var goBad = (await providers.TestAsync(entry)).Snapshot;
        check("OpenCode Go sends BrimDeck UA, parses 3 windows & limit status, distinguishes OpenCode 403 from Cloudflare 403, and redacts 401",
            agent.StartsWith("BrimDeck/", StringComparison.Ordinal) && go.LiveQuota && go.Metrics.Select(m => m.Window).SequenceEqual(new int?[] { 300, 10080, null }) && go.Status.Contains("上限")
            && !noGo.LiveQuota && noGo.Status.Contains("没有订阅 OpenCode Go")
            && !cfBlocked.LiveQuota && !cfBlocked.Status.Contains("没有订阅")
            && goBad.StatusLabel == "密钥无效" && !goBad.Status.Contains("fixture-key"));

        // OpenRouter.
        entry.QuotaSource = ProviderId.OpenRouter;
        string routerKey = """{"data":{"limit":null,"limit_reset":null,"limit_remaining":null,"effective_budget":null,"usage":82.47,"usage_daily":1.5,"usage_monthly":12.25}}""";
        string routerCredits = """{"data":{"total_credits":95,"total_usage":82.47}}""";
        handler.Respond = req => req.RequestUri!.AbsoluteUri switch
        {
            "https://openrouter.ai/api/v1/key" => Reply(routerKey),
            "https://openrouter.ai/api/v1/credits" => routerCredits.Length > 0 ? Reply(routerCredits) : new(HttpStatusCode.Forbidden) { Content = new StringContent("{}") },
            _ => new(HttpStatusCode.NotFound)
        };
        var router = (await providers.TestAsync(entry)).Snapshot;
        routerKey = """{"data":{"limit":20,"limit_reset":"weekly","limit_remaining":15,"effective_budget":{"scope":"member","limit_usd":50,"remaining_usd":5,"reset_interval":"monthly","resets_at":"2026-10-01T00:00:00.000Z"},"usage_daily":0,"usage_monthly":5,"expires_at":"2027-01-01T00:00:00Z"}}""";
        routerCredits = "";
        var routerBudget = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => Rejected();
        var routerBad = (await providers.TestAsync(entry)).Snapshot;
        check("OpenRouter reads credits + UTC daily/monthly spend, applies tighter effective_budget when /credits is 403, and reports 401",
            router is { LiveQuota: true, Scope: "account", Metrics.Count: 3 } && router.Metrics[0].ValueText == "$12.53"
            && router.Metrics[1].ResetAt == DateTimeOffset.Parse("2026-09-21T00:00:00Z") && router.Metrics[2].ResetAt == DateTimeOffset.Parse("2026-10-01T00:00:00Z")
            && routerBudget.Metrics[0] is { Label: "预算余额", Amount: 5, Total: 50, UsedPercent: 90 }
            && routerBad.StatusLabel == "密钥无效");

        // Custom JS sandbox: async/POST/redaction, no CLR access, example template, escaped secret, loop timeout, redirect refusal.
        entry.QuotaSource = ProviderId.Custom;
        entry.Script = """async function fetchUsage(ctx) { const [a,b] = await Promise.all([ctx.http.get("https://example.test/a"),ctx.http.post("https://example.test/b",{body:{value:1}})]); ctx.log(ctx.secrets.key); return {metrics:[{kind:"balance",label:"余额",amount:a.json().balance+b.json().balance,currency:"USD"}]}; }""";
        handler.Respond = _ => Reply("""{"balance":2}""");
        var customOk = await providers.TestAsync(entry);
        entry.Script = """function fetchUsage(ctx) { if (typeof require !== "undefined" || typeof System !== "undefined" || typeof importNamespace !== "undefined" || typeof ctx.http.get.GetType !== "undefined") throw new Error("CLR exposed"); return {metrics:[{kind:"percent",label:"safe",percent:1}]}; }""";
        var customSafe = (await providers.TestAsync(entry)).Snapshot;
        entry.Script = ProviderScripts.Example;
        var customExample = (await providers.TestAsync(entry)).Snapshot;
        secrets.Write(entry.InstanceId, "SCRIPT\"\\CONTEXT");
        entry.Script = """function fetchUsage(ctx) { return {metrics:[{kind:"percent",label:"context",percent:ctx.secrets.key === 'SCRIPT"\\CONTEXT' ? 1 : 0}]}; }""";
        var customEscaped = (await providers.TestAsync(entry)).Snapshot;
        secrets.Write(entry.InstanceId, "fixture-key-a");
        entry.Script = """function fetchUsage(ctx) { throw new Error(ctx.secrets.key); }""";
        var customErr = (await providers.TestAsync(entry)).Snapshot;
        entry.Script = """function fetchUsage() { while (true) {} }""";
        var customLoop = await providers.TestAsync(entry);
        entry.Script = """async function fetchUsage(ctx) { await ctx.http.get("https://example.test/redirect"); return {metrics:[{kind:"percent",label:"bad",percent:0}]}; }""";
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://other.test") } };
        var customRedirect = (await providers.TestAsync(entry)).Snapshot;
        check("Custom JS sandbox supports async HTTP, example template, secret escaping/redaction, CLR isolation, loop timeout, and redirect refusal",
            customOk.Snapshot.LiveQuota && customOk.Snapshot.Metrics[0].Amount == 4 && !string.Join("", customOk.Logs).Contains("fixture-key")
            && customSafe.LiveQuota && customExample.LiveQuota && customExample.Metrics.Count > 0 && customEscaped.Metrics.Single().Percent == 1
            && !customErr.LiveQuota && !customErr.Status.Contains("fixture-key-a")
            && !customLoop.Snapshot.LiveQuota && customLoop.Seconds < 12 && !customRedirect.LiveQuota);

        await RelayStations(check);
    }

    private static async Task RelayStations(Action<string, bool> check)
    {
        var now = DateTimeOffset.Parse("2026-09-20T12:00:00+08:00");
        long today = now.AddHours(-1).ToUnixTimeSeconds(), yesterday = now.AddDays(-1).ToUnixTimeSeconds();
        var entry = new AppEntry { QuotaSource = ProviderId.NewApi, Site = "https://relay.test", SecretRevision = Guid.NewGuid() };
        var secrets = new MemorySecrets(); secrets.Write(entry.InstanceId, "relay-key");
        using var handler = new Handler(); using var http = new HttpClient(handler);
        using var providers = new ConfiguredProviders(secrets, http, () => now);
        long used = 1_000_000; string status = """{"success":true,"data":{"quota_per_unit":500000,"quota_display_type":"USD"}}""";
        string hardLimit = "10", logs = $$$"""{"success":true,"data":[{"type":2,"quota":250000,"created_at":{{{today}}},"other":"x"},{"type":6,"quota":50000,"created_at":{{{today}}}},{"type":2,"quota":100000,"created_at":{{{yesterday}}}}]}""";
        HttpStatusCode statusCode = HttpStatusCode.OK;
        handler.Respond = req => req.RequestUri!.AbsolutePath switch
        {
            "/api/usage/token/" => Reply($$$"""{"code":true,"data":{"object":"token_usage","total_granted":0,"total_used":{{{used}}},"total_available":{{{-used}}},"unlimited_quota":true,"expires_at":0}}"""),
            "/api/status" => new HttpResponseMessage(statusCode) { Content = new StringContent(status) },
            "/v1/dashboard/billing/subscription" => Reply($$$"""{"object":"billing_subscription","hard_limit_usd":{{{hardLimit}}}}"""),
            "/v1/dashboard/billing/usage" => Reply("""{"object":"list","total_usage":250}"""),
            "/api/log/token" => Reply(logs),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found") }
        };
        var first = (await providers.TestAsync(entry)).Snapshot;
        handler.Calls.Clear(); used += 500_000;
        var second = (await providers.TestAsync(entry)).Snapshot;
        bool derivedSameDay = !handler.Calls.Any(c => c.Path == "/api/log/token") && second.Metrics[1].Amount == 1.4m;
        now = now.AddDays(1); handler.Calls.Clear(); await providers.TestAsync(entry);
        bool reloadedNextDay = handler.Calls.Count(c => c.Path == "/api/log/token") == 1;
        now = now.AddDays(1);
        var rows = string.Join(",", Enumerable.Range(0, 1200).Select(i => $$$"""{"type":2,"quota":5000,"created_at":{{{now.AddHours(-1).ToUnixTimeSeconds()}}},"other":"{{{new string('x', 900)}}}"}"""));
        logs = $$$"""{"success":true,"data":[{{{rows}}}]}""";
        var capped = (await providers.TestAsync(entry)).Snapshot;
        statusCode = HttpStatusCode.Forbidden; status = "<!DOCTYPE html><title>Cloudflare</title>";
        var blocked = (await providers.TestAsync(entry)).Snapshot;
        statusCode = HttpStatusCode.OK; status = """{"success":true,"data":{"quota_per_unit":500000,"quota_display_type":"CNY","usd_exchange_rate":7}}""";
        var yuan = (await providers.TestAsync(entry)).Snapshot;
        check("New API relay station computes account/today/total, caches same-day delta, handles >1MB log bound, blocked /status, and CNY rate ambiguity",
            first.Scope == "account" && first.Metrics.Select(m => m.Id).SequenceEqual(["account", "today", "total"]) && first.Metrics[0].Amount == 7.5m && first.Metrics[1].Amount == 0.4m
            && derivedSameDay && reloadedNextDay
            && capped.Metrics.Single(m => m.Id == "today") is { Amount: 12m, AtLeast: true }
            && blocked.LiveQuota && blocked.Metrics.Last() is { Currency: "USD", Amount: 3m }
            && yuan.Metrics.All(m => m.Id != "account") && yuan.Metrics.Last() is { Currency: "CNY", Amount: 21m });

        entry.QuotaSource = ProviderId.Sub2Api;
        handler.Respond = req => req.RequestUri!.AbsolutePath switch
        {
            "/v1/usage" => Reply("""{"mode":"unrestricted","isValid":true,"planName":"钱包余额","balance":50,"unit":"USD","usage":{"today":{"cost":1,"actual_cost":1.5}}}"""),
            "/v1/sub2api/billing" => Reply("""{"object":"sub2api.key_billing","effective_rate_multiplier":1.5}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found") }
        };
        var wallet = (await providers.TestAsync(entry)).Snapshot;
        entry.QuotaSource = ProviderId.NewApi;
        var wrong = (await providers.TestAsync(entry)).Snapshot;
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found") };
        var neither = (await providers.TestAsync(entry)).Snapshot;
        check("Sub2API wallet reports multiplier & today's actual charge, wrong-type station hints Sub2API, and unknown 404 reports HTTP 404",
            wallet.Plan == "1.5×" && wallet.Metrics.Select(m => m.Id).SequenceEqual(["wallet", "today"]) && wallet.Metrics[1].Amount == 1.5m
            && !wrong.LiveQuota && wrong.Status.Contains("Sub2API") && neither.Status.StartsWith("HTTP 404"));
    }

    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private sealed class MemorySecrets : IProviderSecrets
    {
        private readonly Dictionary<Guid, string> _keys = [];
        public string Read(Guid id) => _keys.GetValueOrDefault(id, "");
        public void Write(Guid id, string key) => _keys[id] = key;
        public void Delete(Guid id) => _keys.Remove(id);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Reply("{}");
        public List<(string Path, string? Authorization)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add((request.RequestUri!.AbsolutePath, request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null));
            return Task.FromResult(Respond(request));
        }
    }
}
