using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class PricingCatalogTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var now = DateTimeOffset.Now;
        var priceTime = DateTimeOffset.UtcNow;
        const string catalogJson = """
            {"data":[
              {"id":"openai/gpt-6-astra","pricing":{"prompt":"0.00001","completion":"0.00005","input_cache_read":"0.000001","input_cache_write":"0.0000125","overrides":[{"min_prompt_tokens":272000,"prompt":"0.00002","completion":"0.000075","input_cache_read":"0.000002","input_cache_write":"0.000025"}]}},
              {"id":"anthropic/claude-fable-5.1","pricing":{"prompt":"0.00001","completion":"0.00005","input_cache_read":"0.00000025","input_cache_write":"0.0000125","input_cache_write_1h":"0.00002"}},
              {"id":"anthropic/claude-sonnet-4.5","pricing":{"prompt":"0.000003","completion":"0.000015"}},
              {"id":"vendor/free-model:free","pricing":{"prompt":"0","completion":"0"}},
              {"id":"vendor/dynamic-price","pricing":{"prompt":"-1","completion":"0.00001"}}
            ]}
            """;
        using var handler = new CatalogHandler(catalogJson);
        using var priceClient = new HttpClient(handler);
        var priceDirectory = Path.Combine(root, "prices");
        using var pricing = new Pricing(priceDirectory, priceClient, () => priceTime);
        await pricing.RefreshAsync();
        int builtIn = Pricing.BuiltInModels.Count;
        await pricing.RefreshAsync();
        check("Catalog loads without auth, throttles within 24h, and resolves aliases",
            pricing.ModelCount == 4 + builtIn && handler.Calls == 1 && !handler.SawAuthorization
            && pricing.Find("claude-fable-5-1")?.Model == "anthropic/claude-fable-5.1"
            && pricing.Find("claude-sonnet-4-5-20250929")?.Prices.Input == .000003m
            && pricing.Find("gpt-6-astra-pro") is null && pricing.Find("free-model") is null);

        // DeepSeek built-in USD prices: peak vs off-peak/weekend, bare ID vs catalog ID, manual override.
        var peakEntry = new TokenEntry("dsh:peak", DateTimeOffset.Parse("2026-11-04T02:00:00Z"), "deepseek-flash", 1_000_000, 1_000_000, 0, 0, 1_000_000);
        check("DeepSeek built-in prices halve off-peak/weekends, charge cache writes as input, and support retired Flash alias",
            pricing.Estimate(peakEntry) == 1.506m
            && pricing.Estimate(peakEntry with { Time = DateTimeOffset.Parse("2026-11-04T12:00:00Z") }) == .753m
            && pricing.Estimate(peakEntry with { Time = DateTimeOffset.Parse("2026-11-07T02:00:00Z") }) == .753m
            && pricing.Estimate(peakEntry with { Input = 0, CacheRead = 0, CacheWrite = 1_000_000, Output = 0 }) == .3m
            && pricing.Estimate(peakEntry with { Model = "deepseek-v4-flash" }) == 1.506m);
        using (var deepSeekHandler = new CatalogHandler("""{"data":[{"id":"deepseek/deepseek-v4-pro","pricing":{"prompt":"0.000002","completion":"0.000004"}}]}"""))
        using (var deepSeekClient = new HttpClient(deepSeekHandler))
        using (var deepSeek = new Pricing(Path.Combine(root, "deepseek-prices"), deepSeekClient, () => priceTime))
        {
            await deepSeek.RefreshAsync();
            var pro = peakEntry with { Model = "deepseek-v4-pro", CacheRead = 0 };
            check("DeepSeek bare ID uses built-in price, catalog ID uses catalog, and manual overrides both peak and off-peak",
                deepSeek.Estimate(pro) == 5.28m && deepSeek.Estimate(pro with { Model = "deepseek/deepseek-v4-pro" }) == 6m
                && deepSeek.TrySetManual("deepseek-v4-pro", new(.000001m, .000001m, 0, 0, 0), true, out _)
                && deepSeek.Estimate(pro) == 2m && deepSeek.Estimate(pro with { Time = DateTimeOffset.Parse("2026-11-04T12:00:00Z") }) == 2m);
        }

        // Cache persistence and clock step-back regression.
        using (var cached = new Pricing(priceDirectory, priceClient, () => priceTime))
        {
            await cached.RefreshAsync();
            check("Downloaded catalog survives restart without re-fetching while fresh",
                cached.ModelCount == 4 + builtIn && cached.UpdatedAt == pricing.UpdatedAt && handler.Calls == 1);
        }
        var setBackDirectory = Path.Combine(root, "prices-set-back");
        Directory.CreateDirectory(setBackDirectory);
        File.Copy(Path.Combine(priceDirectory, "model-prices.json"), Path.Combine(setBackDirectory, "model-prices.json"));
        using (var setBackHandler = new CatalogHandler(catalogJson) { Fail = true })
        using (var setBackClient = new HttpClient(setBackHandler))
        using (var setBack = new Pricing(setBackDirectory, setBackClient, () => priceTime.AddHours(-8)))
        {
            bool loadedStale = setBack.ModelCount == 4 + builtIn && setBack.LastError is null && setBack.IsStale;
            await setBack.RefreshAsync();
            check("Catalog saved before clock step-back is marked stale, re-fetched at once, and kept on failure",
                loadedStale && setBackHandler.Calls == 1 && setBack.ModelCount == 4 + builtIn && setBack.LastError is not null);
        }

        // Manual pricing layer: validation, cache fallback rules, precedence over remote refresh, restart & corrupt-file protection.
        var manualDirectory = Path.Combine(root, "manual-prices");
        using var manualHandler = new CatalogHandler(catalogJson);
        using var manualHttp = new HttpClient(manualHandler);
        using var editable = new Pricing(manualDirectory, manualHttp, () => priceTime);
        await editable.RefreshAsync();
        var ownPrice = new TokenPrices(.000002m, .000009m, .0000002m, .0000025m, .000004m);
        check("Manual model add/edit works and rejects case-insensitive duplicates, remote aliases, and invalid values",
            editable.TrySetManual("local/new-model", ownPrice, false, out _)
            && editable.Estimate(new TokenEntry("manual", priceTime, "new-model", 1_000_000, 0, 0, 0, 1_000_000, null)) == 11m
            && !editable.TrySetManual("LOCAL/NEW-MODEL", ownPrice, false, out _)
            && !editable.TrySetManual("claude-sonnet-4-5", ownPrice, false, out _)
            && !editable.TrySetManual("local/invalid", ownPrice with { Input = -1 }, false, out _)
            && !editable.TrySetManual("bad model id", ownPrice, false, out _)
            && editable.TrySetManual("openai/gpt-6-astra", ownPrice, true, out _)
            && editable.TrySetManual("future-model", ownPrice, false, out _));
        var cacheUse = (string model) => new TokenEntry("manual", priceTime, model, 0, 1_000_000, 1_000_000, 1_000_000, 0, null);
        check("Blank manual cache prices fall back to input/write prices while explicit zeros charge nothing",
            editable.TrySetManual("local/blank-cache", new(.000002m, .000008m, null, null, null), false, out _)
            && editable.Find("local/blank-cache")!.Prices.CacheRead is null && editable.Estimate(cacheUse("local/blank-cache")) == 4m
            && editable.TrySetManual("local/write-only", new(.000002m, .000008m, null, .000003m, null), false, out _) && editable.Estimate(cacheUse("local/write-only")) == 6m
            && editable.TrySetManual("local/zero-cache", new(.000002m, .000008m, 0, 0, 0), false, out _) && editable.Estimate(cacheUse("local/zero-cache")) == 0m);
        manualHandler.Json = """{"data":[{"id":"openai/gpt-6-astra","pricing":{"prompt":"0.00008","completion":"0.00005"}},{"id":"vendor/future-model","pricing":{"prompt":"0.0009","completion":"0.0009"}},{"id":"vendor/another-model","pricing":{"prompt":"0.000001","completion":"0.000002"}}]}""";
        await editable.RefreshAsync(true);
        check("Remote refresh preserves manual edits, bare manual IDs, and other catalog rows without injecting remote tiers",
            editable.Find("gpt-6-astra")!.Prices == ownPrice && editable.IsManual("openai/gpt-6-astra") && editable.Find("gpt-6-astra")!.Tiers.Count == 0
            && editable.Find("local/new-model")!.Prices == ownPrice
            && editable.Find("vendor/future-model")!.Prices == ownPrice && editable.Models.Count(m => m.Model.Contains("future-model", StringComparison.Ordinal)) == 1
            && editable.Find("claude-sonnet-4.5") is not null && editable.Find("vendor/another-model") is not null);
        using (var restarted = new Pricing(manualDirectory, manualHttp, () => priceTime))
        {
            await restarted.RefreshAsync();
            check("Manual values survive restart and subsequent refresh",
                restarted.Find("openai/gpt-6-astra")!.Prices == ownPrice && restarted.Find("local/new-model")!.Prices == ownPrice);
        }
        var damagedDirectory = Path.Combine(root, "damaged-manual"); Directory.CreateDirectory(damagedDirectory);
        File.WriteAllText(Path.Combine(damagedDirectory, "manual-model-prices.json"), "broken");
        using (var damaged = new Pricing(damagedDirectory, manualHttp))
            check("Corrupt manual file is preserved and blocks writes",
                damaged.ManualLoadWarning is not null && !damaged.TrySetManual("local/new", ownPrice, false, out _) && File.ReadAllText(Path.Combine(damagedDirectory, "manual-model-prices.json")) == "broken");
        var blockedDirectory = Path.Combine(root, "blocked-manual"); Directory.CreateDirectory(blockedDirectory);
        Directory.CreateDirectory(Path.Combine(blockedDirectory, "manual-model-prices.json.tmp"));
        using (var blocked = new Pricing(blockedDirectory, manualHttp))
            check("Failed atomic manual write does not mutate active catalog",
                !blocked.TrySetManual("local/new", ownPrice, false, out _) && blocked.Find("local/new") is null);

        // Cursor event/billing item parsing and FromReported price recovery.
        var eventItem = UsageService.ParseCursorEvent(Json("""{"timestamp":"1789000000000","model":"composer-2.5","tokenUsage":{"inputTokens":100,"cacheReadTokens":900,"cacheWriteTokens":20,"outputTokens":30,"totalCents":3.45131}}"""));
        var billingItem = UsageService.ParseCursorBillingItem(Json("""{"billingItemId":"b-1","eventTime":"2026-11-02T03:20:43.357Z","product":"grok-bot","chargeCategory":"usage","usageType":"included","usage":{"cache-write-text-tokens":"17128","cached-prompt-text-tokens":"22031","completion-text-tokens":"664","prompt-text-tokens":"4","web-search-calls":"2"},"pricing":{"currency":"USD","contracted":"0.0000000000"},"totalTokens":"39827"}"""));
        check("Cursor events and merged billing items parse disjoint tokens, reported costs, and skip credit grants",
            eventItem is { Total: 1050 } && pricing.Estimate(eventItem) == .0345131m && pricing.Summarize([eventItem]) is { Reported: 1, Estimated: 0, IsEstimate: false }
            && billingItem is { Key: "cursor:b-1", Model: "Grok Bot", Input: 4, CacheRead: 22031, CacheWrite: 17128, Output: 664, Total: 39827, ReportedCostUsd: null }
            && UsageService.ParseCursorBillingItem(Json("""{"billingItemId":"b-2","eventTime":"2026-11-02T03:20:43Z","product":"agent","chargeCategory":"usage","usageType":"on_demand","usage":{"prompt-text-tokens":"10"},"pricing":{"contracted":"0.0123000000"},"displayExtras":{"model":"composer-2.5"}}""")) is { Model: "composer-2.5", ReportedCostUsd: 0.0123m }
            && UsageService.ParseCursorBillingItem(Json("""{"billingItemId":"b-3","eventTime":"2026-11-02T03:20:43Z","chargeCategory":"credit","usageType":"credits","usage":{},"pricing":{"contracted":"-5.0000000000"}}""")) is null);
        TokenEntry Charged(int i, long input, long output, long write, long read, decimal perInput = 2, decimal perOutput = 6) =>
            new($"cursor:{i}", now, "grok-bot-default", input, read, write, 0, output, Math.Round((input * perInput + output * perOutput + write * 2 + read * .5m) / 1_000_000m, 7));
        var charged = new[] { Charged(1, 4, 215, 5954, 0), Charged(2, 120, 3000, 800, 90_000), Charged(3, 7, 40, 0, 12_000), Charged(4, 2000, 900, 15_000, 400_000), Charged(5, 1, 1, 1, 1), Charged(6, 50, 7000, 300, 1_000_000), Charged(7, 900, 20, 10, 5) };
        check("FromReported recovers per-token prices and omits categories without tokens",
            Pricing.FromReported(charged) is { Status: RecoveryStatus.Recovered, Records: 7, Prices: var rec } && rec == new TokenPrices(.000002m, .000006m, .0000005m, .000002m, null)
            && Pricing.FromReported(charged.Select(t => t with { CacheWrite = 0, ReportedCostUsd = t.ReportedCostUsd - t.CacheWrite * 2 / 1_000_000m })).Prices is { CacheWrite: null, CacheRead: .0000005m });
        check("FromReported rejects too-few, inconsistent, undetermined, and estimated-only records",
            Pricing.FromReported(charged[..5]) is { Status: RecoveryStatus.TooFewRecords, Prices: null, Records: 5, Needed: 7 }
            && Pricing.FromReported(charged.Select((t, i) => i == 3 ? Charged(4, 2000, 900, 15_000, 400_000, 4, 12) : t)) is { Status: RecoveryStatus.Inconsistent, Prices: null }
            && Pricing.FromReported(Enumerable.Range(1, 8).Select(i => Charged(i, 10, 20, 30, 40))) is { Status: RecoveryStatus.Undetermined, Prices: null }
            && Pricing.FromReported(charged.Select(t => t with { ReportedCostUsd = null })) is { Status: RecoveryStatus.TooFewRecords, Records: 0 });

        // Core estimation: cache durations, tiers, zero-cost, unknown models, Summarize, Antigravity suffix fallback.
        var entry = new TokenEntry("test", now, "claude-fable-5-1", 1_000_000, 1_000_000, 1_000_000, 1_000_000, 1_000_000);
        var longContext = new TokenEntry("long", now, "gpt-6-astra", 300_000, 0, 0, 0, 100);
        check("Estimate handles cache durations, long-context tiers, zero-cost models, and refuses unknown or unpriced cache",
            pricing.Estimate(entry) == 92.75m && pricing.Estimate(longContext) == 6.0075m && pricing.Estimate(longContext with { Model = "free-model:free" }) == 0
            && pricing.Estimate(entry with { Model = "unreleased-unknown" }) is null
            && pricing.Estimate(entry with { Model = "claude-sonnet-4-5" }) is null
            && pricing.Estimate(longContext with { CacheWriteHour = 10 }) is null
            && pricing.Summarize([entry, entry with { Model = "unknown" }]) is { Estimated: 1, Unpriced: 1, IsEstimate: true });
        using (var agPricing = new Pricing(Path.Combine(root, "antigravity-prices")))
        {
            var agPrice = new TokenPrices(.000001m, .000002m, .0000001m, null, null);
            foreach (var name in new[] { "google/gemini-3.8-flash", "google/gemini-3.1-pro-preview", "anthropic/claude-sonnet-4.6", "openai/gpt-oss-120b" })
                agPricing.TrySetManual(name, agPrice, false, out _);
            var agEntry = new TokenEntry("ag:test", now, "gemini-3.8-flash", 1000, 100, 0, 0, 200);
            var empty = new TokenEntry("ag:empty", now, "", 0, 0, 0, 0, 0);
            check("Antigravity reasoning suffix fallback is confined to Antigravity, respects explicit/reported overrides, and skips empty steps",
                new[] { "gemini-3.8-flash-low", "google/gemini-3.1-pro-preview-high", "claude-sonnet-4.6-thinking", "openai/gpt-oss-120b-medium" }.All(n => agPricing.Estimate(agEntry with { Model = n }) == .00141m)
                && agPricing.Estimate(agEntry with { Key = "other:test", Model = "gemini-3.8-flash-high" }) is null
                && agPricing.Find("gemini-3.8-flash-high") is null
                && agPricing.Estimate(agEntry with { Model = "gemini-3.8-flash-high", ReportedCostUsd = 7m }) == 7m
                && agPricing.TrySetManual("google/gemini-3.8-flash-high", agPrice with { Input = .000003m }, false, out _) && agPricing.Estimate(agEntry with { Model = "gemini-3.8-flash-high" }) == .00341m
                && agPricing.Summarize([empty, agEntry]) is { Estimated: 1, Unpriced: 0 }
                && agPricing.Summarize([empty with { Input = 1 }]) is { Unpriced: 1 }
                && agPricing.Summarize([empty with { ReportedCostUsd = 2m }]) is { Amount: 2m, Reported: 1 });
        }

        // Daily refresh cycle, failure backoff, clock step-back recovery, empty remote guard, offline first start.
        priceTime = priceTime.AddHours(24);
        handler.Json = catalogJson.Replace("0.000003", "0.000004", StringComparison.Ordinal).Replace("vendor/dynamic-price", "vendor/new-catalog-model", StringComparison.Ordinal).Replace("\"-1\"", "\"0.000001\"", StringComparison.Ordinal);
        await pricing.RefreshAsync();
        check("Daily refresh updates prices and adds new remote models",
            handler.Calls == 2 && pricing.ModelCount == 5 + builtIn && pricing.Find("claude-sonnet-4-5")?.Prices.Input == .000004m && pricing.Find("new-catalog-model") is not null);
        handler.Fail = true;
        await pricing.RefreshAsync(true);
        bool keptOnFail = pricing.ModelCount == 5 + builtIn && pricing.LastError is not null;
        await pricing.RefreshAsync();
        bool noImmediateRetry = handler.Calls == 3;
        handler.Fail = false;
        priceTime = priceTime.AddHours(24);
        await pricing.RefreshAsync();
        priceTime = priceTime.AddHours(-8);
        await pricing.RefreshAsync();
        check("Network failure preserves cache until next cycle, and clock step-back refreshes immediately",
            keptOnFail && noImmediateRetry && handler.Calls == 5 && pricing.LastError is null);
        var cacheBefore = File.ReadAllText(Path.Combine(priceDirectory, "model-prices.json"));
        handler.Json = "{\"data\":[]}";
        await pricing.RefreshAsync(true);
        check("Empty remote response cannot erase valid prices",
            pricing.ModelCount == 5 + builtIn && File.ReadAllText(Path.Combine(priceDirectory, "model-prices.json")) == cacheBefore);
        using (var missing = new Pricing(Path.Combine(root, "no-cache"), priceClient, () => priceTime))
        {
            await missing.RefreshAsync();
            check("Offline first start keeps built-in prices and reported costs",
                missing.ModelCount == builtIn && missing.Estimate(entry) is null && missing.Estimate(peakEntry) == 1.506m
                && missing.Estimate(eventItem!) == .0345131m && missing.LastError is not null);
        }

        await OfficialEndpoints(root, check);
        MaasAndSeed(root, check);
    }

    // Maker official endpoint prices (merged from OfficialPriceTests).
    private static async Task OfficialEndpoints(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "official-prices"); Directory.CreateDirectory(folder);
        static TokenPrices Price(int n) => new(n * 1e-6m, n * 5e-6m, n * 1e-7m, null, null);
        static string JsonPrice(TokenPrices p) => $$"""{"prompt":"{{p.Input}}","completion":"{{p.Output}}","input_cache_read":"{{p.CacheRead}}"}""";
        var catalog = new (string Id, int Price)[] { ("z-ai/glm-5.3", 1), ("x-ai/grok-4.7", 2), ("deepseek/deepseek-v3.2", 3), ("google/gemini-4-argon", 1) };
        string catalogJson = "{\"data\":[" + string.Join(",", catalog.Select(x => $$"""{"id":"{{x.Id}}","pricing":{{JsonPrice(Price(x.Price))}}}""")) + "]}";
        static string Endpoint(string tag, int price) => $$"""{"provider_name":"x","tag":"{{tag}}","pricing":{{JsonPrice(Price(price))}}}""";
        static string Endpoints(params string[] items) => "{\"data\":{\"endpoints\":[" + string.Join(",", items) + "]}}";
        var endpoints = new Dictionary<string, string>
        {
            ["z-ai/glm-5.3"] = Endpoints(Endpoint("wafer/us", 1), Endpoint("mistral/zdr", 4), Endpoint("alibaba", 6), Endpoint("z-ai/fp8", 5)),
            ["x-ai/grok-4.7"] = Endpoints(Endpoint("xai/zdr", 9), Endpoint("xai", 6), Endpoint("xai/priority", 12)),
            ["google/gemini-4-argon"] = Endpoints(Endpoint("google-ai-studio/flex", 1), Endpoint("google-vertex/global", 8), Endpoint("google-ai-studio", 7)),
            ["deepseek/deepseek-v3.2"] = Endpoints(Endpoint("streamlake/fp8", 2), Endpoint("azure/us", 4)),
        };
        var now = DateTimeOffset.Parse("2026-10-26T12:00:00Z");
        bool fail = false; var asked = new List<string>();
        using var http = new HttpClient(new RouteHandler(uri =>
        {
            if (fail) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") };
            var path = uri.AbsolutePath;
            if (path == "/api/v1/models") return new(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") };
            var model = path["/api/v1/models/".Length..^"/endpoints".Length];
            lock (asked) asked.Add(model);
            return new(HttpStatusCode.OK) { Content = new StringContent(endpoints.GetValueOrDefault(model, "{}"), Encoding.UTF8, "application/json") };
        }));
        TokenEntry Record(string model) => new("dsh:" + model, now, model, 1000, 0, 0, 0, 100);
        static decimal Cost(TokenPrices p) => 1000 * p.Input + 100 * p.Output;

        using (var pricing = new Pricing(folder, http, () => now))
        {
            await pricing.RefreshAsync();
            bool catalogFirst = pricing.Estimate(Record("glm-5.3")) == Cost(Price(1)) && pricing.Estimate(Record("grok-4.7")) == Cost(Price(2))
                && pricing.Estimate(Record("gemini-4-argon")) == Cost(Price(1)) && pricing.Estimate(Record("deepseek-v3.2")) == Cost(Price(3));
            asked.Clear();
            await pricing.RefreshAsync();
            check("Maker official endpoint prices replace cheapest host, match alternate slugs, exclude zdr/priority, and keep catalog when absent",
                catalogFirst && asked.Order().SequenceEqual(["deepseek/deepseek-v3.2", "google/gemini-4-argon", "x-ai/grok-4.7", "z-ai/glm-5.3"])
                && pricing.Estimate(Record("glm-5.3")) == Cost(Price(5))
                && pricing.Estimate(Record("grok-4.7")) == Cost(Price(6)) && pricing.Estimate(Record("gemini-4-argon")) == Cost(Price(7))
                && pricing.Estimate(Record("deepseek-v3.2")) == Cost(Price(3)));
            asked.Clear();
            now = now.AddDays(1);
            endpoints["z-ai/glm-5.3"] = Endpoints(Endpoint("wafer/us", 1));
            await pricing.RefreshAsync(); await pricing.RefreshAsync();
            check("Official prices refresh after 24h and retain previous official price when maker endpoint disappears",
                asked.Contains("z-ai/glm-5.3") && pricing.Estimate(Record("glm-5.3")) == Cost(Price(5)));
        }
        fail = true;
        using (var restarted = new Pricing(folder, http, () => now))
        {
            await restarted.RefreshAsync();
            check("Saved official prices apply after an offline restart",
                restarted.Estimate(Record("glm-5.3")) == Cost(Price(5)) && restarted.Estimate(Record("grok-4.7")) == Cost(Price(6)));
        }
        var legacyFolder = Path.Combine(root, "official-prices-legacy"); Directory.CreateDirectory(legacyFolder);
        File.WriteAllText(Path.Combine(legacyFolder, Pricing.LegacyOfficialFile),
            """{"updatedAt":"2026-10-20T00:00:00Z","models":[{"Model":"moonshotai/kimi-k3","Prices":{"Input":0.000003,"Output":0.000015,"CacheRead":0.0000003,"CacheWrite":null,"CacheWriteHour":null},"Tiers":[]}]}""");
        using (var legacy = new Pricing(legacyFolder, http, () => now))
            check("Legacy Moonshot official price file and ParseOfficial tag filtering remain compatible",
                legacy.Models.SingleOrDefault(m => m.Model == "moonshotai/kimi-k3") is { Prices.Input: 0.000003m }
                && Pricing.ParseOfficial(JsonDocument.Parse(endpoints["x-ai/grok-4.7"]).RootElement, "x-ai/grok-4.7").Select(m => m.Prices).SequenceEqual([Price(6)])
                && Pricing.ParseOfficial(JsonDocument.Parse(endpoints["deepseek/deepseek-v3.2"]).RootElement, "deepseek/deepseek-v3.2").Count == 0
                && Pricing.ParseOfficial(JsonDocument.Parse(endpoints["x-ai/grok-4.7"]).RootElement, "grok-4.7").Count == 0);
    }

    // MaaS gateway and ByteDance Seed pricing rules (merged from MaasPricingTests & SeedPricingTests).
    private static void MaasAndSeed(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "maas-seed-prices"); Directory.CreateDirectory(folder);
        TokenPrices Price(int n) => new(n * .000001m, n * .000005m, n * .0000001m, null, null);
        var catalog = new (string Id, int N)[]
        {
            ("z-ai/glm-5.2", 3), ("z-ai/glm-5.3", 4), ("z-ai/glm-5.3-flash", 5),
            ("deepseek/deepseek-v4-flash", 6), ("qwen/qwen3.8-flash", 13), ("minimax/minimax-m3", 14),
            ("bytedance-seed/seed-2-1-turbo", 1), ("bytedance-seed/seed-2-1-pro-1203", 4), ("acme/model-2-1", 5)
        };
        File.WriteAllText(Path.Combine(folder, "model-prices.json"), JsonSerializer.Serialize(new
        {
            updatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            models = catalog.Select(x => new ModelPrice(x.Id, Price(x.N), [])).ToArray()
        }));
        using var pricing = new Pricing(folder);
        var entry = new TokenEntry("claude:maas", DateTimeOffset.Now, "", 1000, 2000, 0, 0, 100);
        decimal Cost(int n) { var p = Price(n); return 1000 * p.Input + 100 * p.Output + 2000 * p.CacheRead!.Value; }
        bool All(int n, params string[] names) => names.All(name => pricing.Estimate(entry with { Model = name }) == Cost(n));
        bool None(params string[] names) => names.All(name => pricing.Estimate(entry with { Model = name }) is null);

        var peak = entry with { Time = DateTimeOffset.Parse("2026-11-04T02:00:00Z") };
        decimal flashPeak = 1000 * .0000003m + 100 * .0000012m + 2000 * .000000006m;
        check("MaaS gateway names strip provider/channel/release words, match Auto routes, and use DeepSeek built-in price",
            All(3, "maas-glm-5.2", "maas-glm-5-2-260617", "GLM-5.2-Auto(Tencent-MaaS)")
            && All(4, "maas-glm-5.3-newcloud") && All(5, "maas-glm-5.3-flash-tencent-codeagent")
            && All(13, "maas-qwen3.8-flash-aliyun-codeagent") && All(14, "maas-MiniMax-M3")
            && pricing.Estimate(peak with { Model = "maas-DeepSeek-V4-Flash-volcengine-codeagent" }) == flashPeak
            && pricing.Estimate(peak with { Model = "maas-deepseek-v4-flash-ga-260731" }) == flashPeak);
        check("MaaS rules refuse non-MaaS, unlisted versions, and misordered model words, and yield to exact manual price",
            None("glm-5.3-volcengine-codeagent", "maas-", "maas-glm-5.4-volcengine-codeagent", "maas-glm-5.3-tencent-flash")
            && pricing.TrySetManual("maas-glm-5.2-tencent-codeagent", Price(20), false, out _)
            && All(20, "maas-glm-5.2-tencent-codeagent") && All(3, "maas-glm-5.2-volcengine-codeagent"));

        decimal seedPro = 1000 * .000001m + 2000 * .0000002m + 100 * .000005m;
        var large = entry with { Input = 100_000, CacheRead = 50_000, Output = 1_000 };
        check("Seed dotted/dashed/dated/app-prefixed/MaaS names and Seed 2.1 Pro & tiered Seed 2.0 Code built-ins resolve",
            All(1, "Seed-2.1-Turbo", "bytedance-seed/seed-2-1-turbo", "Seed-2.1-Turbo-0915", "Dola-Seed-2.1-Turbo", "maas-seed-2-1-turbo-volcengine-codeagent")
            && All(4, "Seed-2.1-Pro-1203")
            && pricing.Estimate(entry with { Model = "Seed-2.1-Pro-0915" }) == seedPro
            && pricing.Estimate(entry with { Model = "Doubao-Seed-2.1-Pro" }) == seedPro
            && pricing.Estimate(entry with { Model = "Seed-2.1-Pro", Input = 0, CacheRead = 0, CacheWrite = 1000, Output = 0 }) == 1000 * .000001m
            && pricing.Estimate(entry with { Model = "Dola-Seed-2.0-Code" }) == 1000 * .0000005m + 2000 * .0000001m + 100 * .000003m
            && pricing.Estimate(large with { Model = "Dola-Seed-2.0-Code" }) == 100_000 * .000001m + 50_000 * .0000002m + 1_000 * .000006m);
        check("Unlisted Seed names and non-Seed dotted names stay unpriced, and manual Seed price wins",
            None("Seed-Code", "Seed-2.2-Turbo", "Seed-2.1-Turbo-1399", "Doubao-Seed-Code", "acme/model-2.1")
            && pricing.TrySetManual("Seed-2.1-Pro", Price(6), true, out _) && All(6, "Seed-2.1-Pro-0915", "seed-2-1-pro"));
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private sealed class RouteHandler(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply(request.RequestUri!));
    }
}

sealed class CatalogHandler(string json) : HttpMessageHandler
{
    public string Json { get; set; } = json;
    public bool Fail { get; set; }
    public int Calls { get; private set; }
    public bool SawAuthorization { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Only catalog requests are counted; the Moonshot AI endpoint requests that follow each update are not.
        if (request.RequestUri!.AbsolutePath == "/api/v1/models") Calls++;
        SawAuthorization |= request.Headers.Authorization is not null;
        return Task.FromResult(new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent(Json) });
    }
}
