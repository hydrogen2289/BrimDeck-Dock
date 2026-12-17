using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

// Cursor legacy & merged-plan usage pagination, account switching, and weekly spend-fitted pricing (absorbs CursorPricesTests).
static class CursorUsageTests
{
    private static readonly decimal[] Truth = [0.000003m, 0.000015m, 0.0000003m, 0.00000375m];

    public static async Task Run(string root, Action<string, bool> check)
    {
        var today = new DateTime(2026, 10, 25);
        var clock = new DateTimeOffset(today.AddHours(12));
        var desktop = new Desktop { Token = Token("auth0|A") };
        using var handler = new Handler();
        handler.Days["auth0|A"] = new()
        {
            [today] = Records("a", today, 2),
            [today.AddDays(-1)] = Records("a", today.AddDays(-1), 1001),
            [today.AddDays(-5)] = Enumerable.Range(0, 3).Select(i => Record("same-" + i, today.AddDays(-5).AddHours(9))).ToList(),
        };
        handler.Days["auth0|B"] = new() { [today] = Records("b", today, 1) };
        using var http = new HttpClient(handler);
        var locations = DataLocations.Resolve(Path.Combine(root, "cursor-home"), Path.Combine(root, "cursor-roaming"), root, null, null);
        using var service = new UsageService(desktop, locations, http, () => clock);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Cursor }] };
        settings.Normalize();
        async Task<ProviderSnapshot> Refresh() => (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Cursor);

        handler.FailAfter = 5;
        var first = await Refresh();
        handler.FailAfter = null; handler.Calls.Clear(); clock = clock.AddMinutes(1);
        var second = await Refresh();
        bool resumedMissing = second.UsageComplete && second.Entries.Count == 1006 && handler.Calls.Contains((today, 1))
            && !handler.Calls.Any(call => call.Day == today.AddDays(-1) || call.Day == today.AddDays(-2) || call.Day == today.AddDays(-3))
            && second.Entries.Count(entry => entry.Time == new DateTimeOffset(today.AddDays(-5).AddHours(9))) == 3;
        handler.Calls.Clear(); clock = clock.AddMinutes(1);
        var third = await Refresh();
        bool steadyTodayOnly = third.UsageComplete && third.Entries.Count == 1006 && handler.Calls.SequenceEqual([(today, 1)]);
        handler.Calls.Clear(); desktop.Token = Token("auth0|B");
        var switched = await Refresh();
        check("Legacy Cursor caches complete days across failures, deduplicates by event id, refreshes only today, and resets on account switch",
            first.Quotas.Count > 0 && first.UsageAvailable && !first.UsageComplete && first.Entries.Count == 1003
            && resumedMissing && steadyTodayOnly
            && switched.UsageComplete && switched.Entries.Single().Key == "cursor:b-1025-0"
            && switched.Quotas.Select(q => q.UsedPercent).Order().SequenceEqual([3, 10, 20]) && switched.Plan == "ultra");

        // Merged plan: single weekly quota + range-paged billing items + partial recovery + out-of-order day-by-day fallback.
        handler.Unified = true; handler.Calls.Clear();
        handler.Billing.AddRange([BillingItem("g-1", today.AddHours(9)), BillingItem("g-2", today.AddHours(10)), BillingItem("g-3", today.AddHours(11)),
            BillingItem("g-old", today.AddDays(-2).AddHours(9))]);
        var merged = await Refresh();
        handler.Billing.Add(BillingItem("g-older", today.AddDays(-10).AddHours(9)));
        handler.BillingCalls.Clear(); handler.BillingFailAfter = 2; desktop.Token = Token("auth0|C");
        var partial = await Refresh();
        handler.BillingCalls.Clear(); handler.BillingFailAfter = null; clock = clock.AddMinutes(1);
        var resumed = await Refresh();
        bool resumedRange = resumed.UsageComplete && resumed.Entries.Count == 5
            && handler.BillingCalls.SequenceEqual([(today, ""), (today, "2"), (today.AddDays(-29), "")]);
        handler.BillingCalls.Clear(); handler.BillingUnordered = true; desktop.Token = Token("auth0|D");
        var unordered = await Refresh();
        check("Merged Cursor plan reads one weekly quota and range-paged billing items, resumes partial pages, and falls back per-day when unordered",
            merged.Quotas.Count == 1 && merged.Quotas[0] is { UsedPercent: 12.5, Minutes: 10080 } && merged.Plan == "Premium"
            && merged.UsageComplete && handler.Calls.Count == 0 && merged.Entries.Select(e => e.Key).SequenceEqual(["cursor:g-old", "cursor:g-1", "cursor:g-2", "cursor:g-3"])
            && partial.UsageAvailable && !partial.UsageComplete && partial.Entries.Select(e => e.Key).SequenceEqual(["cursor:g-1", "cursor:g-2", "cursor:g-3"])
            && resumedRange
            && unordered.UsageComplete && unordered.Entries.Count == 5 && handler.BillingCalls.Any(call => call.Day == today.AddDays(-10)));

        await FittedPrices(root, check);
    }

    // Merged from CursorPricesTests: fitting per-token prices from weekly cents, cutoff selection, persistence, and post-reset pricing.
    private static async Task FittedPrices(string root, Action<string, bool> check)
    {
        var start = new DateTimeOffset(2026, 11, 2, 3, 0, 0, TimeSpan.Zero);
        var records = Enumerable.Range(0, 40).Select(i => FitRecord(i, start.AddMinutes(7 * i + 1))).ToList();
        var rows = records.Select((_, i) => (Sum(records.Take(i + 1)), Math.Floor((double)records.Take(i + 1).Sum(Cost) * 100))).ToList();
        var fitted = CursorPrices.Fit(rows);
        decimal truth = records.Sum(Cost), worked = fitted is null ? 0 : records.Sum(r => Price(r, fitted));
        check("CursorPrices.Fit recovers prices within 2% and rejects <20 cents or inconsistent readings",
            fitted is not null && Math.Abs(worked - truth) <= truth * 0.02m
            && CursorPrices.Fit(rows.Where(r => r.Item2 < 20).ToList()) is null
            && CursorPrices.Fit(rows.Select((r, i) => (r.Item1, i % 2 == 0 ? r.Item2 : r.Item2 * 1.5)).ToList()) is null);

        var path = Path.Combine(root, "cursor-prices", CursorPrices.FileName);
        var kept = new CursorPrices(path); kept.Use("auth0|A");
        kept.Add(start, 10, start.AddHours(1)); kept.Add(start, 10, start.AddHours(2));
        var near = new TokenEntry("near", start.AddHours(2).AddMinutes(-1), "Grok Bot", 1, 0, 0, 0, 1);
        kept.Add(start, 12, start.AddHours(3));
        kept.Update([near], (_, _) => true, start.AddHours(4));
        var busy = new CursorSpendSample(start, 30, start.AddHours(5), start.AddHours(5).AddMinutes(2));
        kept.Save();
        var again = new CursorPrices(path); again.Use("auth0|A");
        bool persistedForA = again.Samples.Count == 2 && again.Samples[0].Checked && again.Samples[0].Cutoff is not null && again.Samples[1].Tokens is not null;
        again.Use("auth0|B");
        var shares = new CursorPrices(null);
        DateTimeOffset t1 = start.AddHours(2), t2 = start.AddHours(5);
        shares.Samples.AddRange([new(start, 30, t1, t1) { Tokens = [1, 1, 1, 1], Cutoff = t1 }, new(start, 50, t2, t2) { Tokens = [2, 2, 2, 2], Cutoff = t2 }]);
        var costs = shares.Costs([new("a", start.AddHours(1), "Grok Bot", 0, 100, 0, 0, 0), new("b", t1, "Grok Bot", 0, 300, 0, 0, 0), new("c", start.AddHours(3), "Grok Bot", 0, 1000, 0, 0, 0), new("d", t2.AddMinutes(1), "Grok Bot", 0, 50, 0, 0, 0)]);
        check("CursorPrices cutoff selection, account-isolated disk cache, and proportional provisional cost sharing work",
            kept.Samples[0] is { Checked: true, Tokens: [0, 0, 0, 0] } && kept.Samples[1] is { Checked: false, Tokens: [1, 1, 0, 0] }
            && CursorPrices.Cutoff(busy, [start.AddHours(5).AddMinutes(-2), start.AddHours(5).AddMinutes(-1), start.AddHours(5).AddMinutes(1), start.AddHours(5).AddMinutes(2)], start.AddDays(1)) is null
            && CursorPrices.Cutoff(busy with { First = start.AddHours(4) }, [], start.AddHours(5)) == start.AddHours(5)
            && persistedForA && again.Samples.Count == 0 && !File.ReadAllText(path).Contains("auth0|A", StringComparison.Ordinal)
            && costs.Count == 3 && costs["a"] == 0.075m && costs["b"] == 0.225m && costs["c"] == 0.2m);

        // End-to-end refreshes: provisional sharing -> fitted prices -> next-day reading counts -> survives restart & weekly reset.
        var today = new DateTime(2026, 11, 2);
        var week = new DateTimeOffset(today.AddHours(3));
        var clock = new DateTimeOffset(today.AddHours(8));
        var cache = Path.Combine(root, "cursor-refresh", CursorPrices.FileName);
        using var handler = new PriceHandler { Week = week, Now = clock };
        using var http = new HttpClient(handler);
        var locations = DataLocations.Resolve(Path.Combine(root, "cursor-prices-home"), Path.Combine(root, "cursor-prices-roaming"), root, null, null);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Cursor }] }; settings.Normalize();
        async Task<ProviderSnapshot> Refresh(UsageService svc) => (await svc.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Cursor);
        bool provisionalOk = false, fittedOk = false, nextDayOk = false;
        using (var service = new UsageService(new Desktop { Token = Token("auth0|A") }, locations, http, () => clock, cursorPriceCache: cache))
        {
            await Refresh(service);
            ProviderSnapshot last = default!;
            for (int i = 0; i < 14; i++)
            {
                clock = clock.AddMinutes(11);
                handler.Records.Add(FitRecord(i, clock.AddMinutes(-6)));
                handler.Now = clock;
                last = await Refresh(service);
                if (i == 2) provisionalOk = last.Entries.Count == 3 && last.Entries.Take(2).All(e => e.FittedCost && e.ReportedCostUsd > 0) && last.Entries[2].ReportedCostUsd is null;
            }
            decimal totalTruth = handler.Records.Sum(Cost), shown = last.Entries.Sum(e => e.ReportedCostUsd ?? 0);
            fittedOk = last.Entries.Count == 14 && last.Entries.All(e => e.FittedCost) && Math.Abs(shown - totalTruth) <= totalTruth * 0.03m && File.Exists(cache);
            var nextDay = new DateTimeOffset(today.AddDays(1));
            handler.Records.Add(FitRecord(20, nextDay.AddHours(9)));
            clock = nextDay.AddHours(10); handler.Now = clock; await Refresh(service);
            clock = clock.AddMinutes(15); handler.Now = clock; await Refresh(service);
            var saved = new CursorPrices(cache); saved.Use("auth0|A");
            nextDayOk = saved.Samples[^1] is { First: var f, Tokens: not null, Cutoff: { } c } && f == nextDay.AddHours(10) && c == nextDay.AddHours(10).AddMinutes(5);
        }
        decimal all = handler.Records.Sum(Cost);
        clock = clock.AddDays(7); handler.Week = week.AddDays(7); handler.Now = clock;
        ProviderSnapshot afterReset;
        using (var restarted = new UsageService(new Desktop { Token = Token("auth0|A") }, locations, http, () => clock, cursorPriceCache: cache))
            afterReset = await Refresh(restarted);
        check("Cursor merged-plan pricing shares provisionally, fits prices, accepts cross-day readings, and survives restart + weekly reset",
            provisionalOk && fittedOk && nextDayOk
            && afterReset.Entries.Count == 15 && afterReset.Entries.All(e => e.FittedCost)
            && Math.Abs(afterReset.Entries.Sum(e => e.ReportedCostUsd ?? 0) - all) <= all * 0.03m);
    }

    private static TokenEntry FitRecord(int i, DateTimeOffset time) => new($"cursor:r{i}", time, "Grok Bot",
        200 + i * 37 % 900, 30000 + i * 7919 % 60000, 500 + i * 3571 % 9000, 0, 100 + i * 211 % 2500);
    private static decimal Cost(TokenEntry e) => e.Input * Truth[0] + e.Output * Truth[1] + e.CacheRead * Truth[2] + e.CacheWrite * Truth[3];
    private static decimal Price(TokenEntry e, TokenPrices p) => e.Input * p.Input + e.Output * p.Output + e.CacheRead * (p.CacheRead ?? 0) + e.CacheWrite * (p.CacheWrite ?? 0);
    private static long[] Sum(IEnumerable<TokenEntry> entries) { var l = entries.ToList(); return [l.Sum(e => e.Input), l.Sum(e => e.Output), l.Sum(e => e.CacheRead), l.Sum(e => e.CacheWrite)]; }

    private static string Token(string subject) =>
        "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { sub = subject }))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";
    private static List<string> Records(string prefix, DateTime day, int count) => Enumerable.Range(0, count).Select(i => Record($"{prefix}-{day:MMdd}-{i}", day.AddMinutes(i))).ToList();
    private static string Record(string id, DateTime time) =>
        $$"""{"timestamp":"{{new DateTimeOffset(time).ToUnixTimeMilliseconds()}}","model":"composer-2.5","tokenUsage":{"inputTokens":10,"outputTokens":5,"totalCents":0.5},"usageEventId":"{{id}}"}""";
    private static (DateTimeOffset Time, string Json) BillingItem(string id, DateTime time) => (new DateTimeOffset(time),
        $$"""{"billingItemId":"{{id}}","eventTime":"{{new DateTimeOffset(time).UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}}","product":"grok-bot","chargeCategory":"usage","usageType":"included","usage":{"prompt-text-tokens":"100","cached-prompt-text-tokens":"900","cache-write-text-tokens":"20","completion-text-tokens":"30"},"pricing":{"currency":"USD","contracted":"0.0000000000"},"totalTokens":"1050"}""");

    private sealed class Desktop : IDesktopSources
    {
        public string Token { get; set; } = "";
        public string? ReadCursorToken(string database) => Token;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Dictionary<string, Dictionary<DateTime, List<string>>> Days { get; } = [];
        public List<(DateTime Day, int Page)> Calls { get; } = [];
        public int? FailAfter { get; set; }
        public bool Unified { get; set; }
        public List<(DateTimeOffset Time, string Json)> Billing { get; } = [];
        public List<(DateTime Day, string Cursor)> BillingCalls { get; } = [];
        public int? BillingFailAfter { get; set; }
        public bool BillingUnordered { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/GetCurrentPeriodUsage", StringComparison.Ordinal))
                return Reply(Unified
                    ? """{"billingCycleStart":"1793589134270","billingCycleEnd":"1794193934270","planUsage":{"autoPercentUsed":12.5,"apiPercentUsed":0,"totalPercentUsed":12.5}}"""
                    : """{"planUsage":{"autoPercentUsed":10,"apiPercentUsed":20},"billingCycleEnd":"1793735420000","membershipType":"ultra"}""");
            if (path.EndsWith("/GetSandUsageStatus", StringComparison.Ordinal))
                return Reply(Unified
                    ? """{"nextResetTimestampUtc":"2026-11-09T03:12:14.270Z","usagePercent":12.5,"cursorPlanName":"Premium","isUnified":true}"""
                    : """{"nextResetTimestampUtc":"2026-10-30T03:12:14.270Z","usagePercent":3}""");
            if (path == "/api/dashboard/v2/usage-status") return Reply("{}");
            if (path == "/api/dashboard/v2/query-billing-items")
            {
                if (BillingFailAfter is { } billingLimit && BillingCalls.Count >= billingLimit) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
                DateTimeOffset from = DateTimeOffset.Parse(query["startTime"]!), to = DateTimeOffset.Parse(query["endTime"]!);
                int skip = int.Parse(query["cursor"] ?? "0");
                BillingCalls.Add((from.LocalDateTime.Date, query["cursor"] ?? ""));
                var inRange = Billing.Where(item => item.Time >= from && item.Time < to);
                var items = (BillingUnordered ? inRange.OrderBy(item => item.Time) : inRange.OrderByDescending(item => item.Time)).Skip(skip).ToList();
                bool more = items.Count > 2;
                return Reply("{\"data\":[" + string.Join(",", items.Take(2).Select(item => item.Json)) + "],\"pagination\":" + (more ? $"{{\"hasMore\":true,\"nextCursor\":\"{skip + 2}\"}}" : "{\"hasMore\":false}") + "}");
            }
            if (!path.EndsWith("/GetFilteredUsageEvents", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected Cursor destination " + path);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            long start = long.Parse(body.RootElement.GetProperty("startDate").GetString()!), end = long.Parse(body.RootElement.GetProperty("endDate").GetString()!);
            int page = body.RootElement.GetProperty("page").GetInt32(), size = body.RootElement.GetProperty("pageSize").GetInt32();
            var day = DateTimeOffset.FromUnixTimeMilliseconds(start).LocalDateTime.Date;
            if (FailAfter is { } limit && Calls.Count >= limit) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Calls.Add((day, page));
            var token = request.Headers.Authorization?.Parameter ?? "";
            var account = Days.Keys.Single(name => token == Token(name));
            var records = Days[account].Values.SelectMany(list => list)
                .Select(text => (Text: text, Time: long.Parse(JsonDocument.Parse(text).RootElement.GetProperty("timestamp").GetString()!)))
                .Where(item => item.Time >= start && item.Time <= end).OrderByDescending(item => item.Time).Select(item => item.Text).ToList();
            if (records.Count == 0) return Reply("{}");
            var rows = records.Skip((page - 1) * size).Take(size).ToList();
            return Reply(rows.Count == 0 ? $$"""{"totalUsageEventsCount":"{{records.Count}}"}"""
                : $$"""{"totalUsageEventsCount":"{{records.Count}}","usageEventsDisplay":[{{string.Join(",", rows)}}]}""");
        }
        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class PriceHandler : HttpMessageHandler
    {
        public List<TokenEntry> Records { get; } = [];
        public DateTimeOffset Week { get; set; }
        public DateTimeOffset Now { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string Ms(DateTimeOffset time) => time.ToUnixTimeMilliseconds().ToString();
            if (path.EndsWith("/GetSandUsageStatus", StringComparison.Ordinal)) return Reply("""{"usagePercent":1,"cursorPlanName":"Premium","isUnified":true}""");
            if (path.EndsWith("/GetCurrentPeriodUsage", StringComparison.Ordinal))
                return Reply($$$"""{"billingCycleStart":"{{{Ms(Week)}}}","billingCycleEnd":"{{{Ms(Week.AddDays(7))}}}","planUsage":{"totalPercentUsed":1}}""");
            if (path == "/api/dashboard/v2/usage-status")
            {
                var cents = Math.Floor(Records.Where(r => r.Time >= Week && r.Time <= Now.AddMinutes(-1)).Sum(Cost) * 100);
                return Reply($$$"""{"weeklyIncludedUsage":{"usedCents":{{{cents}}},"budgetCents":4615,"periodStart":"{{{Week.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}}}"}}""");
            }
            if (path == "/api/dashboard/v2/query-billing-items")
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                DateTimeOffset from = DateTimeOffset.Parse(query["startTime"]!), to = DateTimeOffset.Parse(query["endTime"]!);
                var items = Records.Where(r => r.Time >= from && r.Time < to && r.Time <= Now).Select(r =>
                    $$$"""{"billingItemId":"{{{r.Key[7..]}}}","eventTime":"{{{r.Time.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}}}","product":"grok-bot","chargeCategory":"usage","usageType":"included","usage":{"prompt-text-tokens":"{{{r.Input}}}","cached-prompt-text-tokens":"{{{r.CacheRead}}}","cache-write-text-tokens":"{{{r.CacheWrite}}}","completion-text-tokens":"{{{r.Output}}}"},"pricing":{"currency":"USD","contracted":"0.0000000000"}}""");
                return Reply("{\"data\":[" + string.Join(",", items) + "],\"pagination\":{\"hasMore\":false}}");
            }
            throw new InvalidOperationException("Unexpected Cursor destination " + path);
        }
        private static Task<HttpResponseMessage> Reply(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
