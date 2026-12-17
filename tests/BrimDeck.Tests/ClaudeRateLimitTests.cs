using System.Net;
using System.Text.Json;
using BrimDeck.Core;

// The pause after a 429 from the Claude quota API, and the reading kept from before it.
static class ClaudeRateLimitTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        Pure(check);
        await Service(root, check);
    }

    static HttpResponseMessage Limited(string? retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    }

    static void Pure(Action<string, bool> check)
    {
        var at = new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero);
        TimeSpan Delay(int failures, TimeSpan? told = null, double jitter = 0) => RateLimitBackoff.Delay(failures, told, jitter);
        var limit = new RateLimitBackoff();
        limit.Fail(at, TimeSpan.FromHours(2), 0);
        var back = at.AddDays(-2);
        check("Retry-After parsing, backoff bounds, jitter floor, and clock step-back cap hold",
            RateLimitedException.From(Limited("120")).RetryAfter(at) == TimeSpan.FromSeconds(120)
            && RateLimitedException.From(Limited("Wed, 21 Oct 2026 07:28:00 GMT")).RetryAfter(at) == TimeSpan.FromMinutes(28)
            && RateLimitedException.From(Limited(null)).RetryAfter(at) is null && RateLimitedException.From(Limited("soon")).RetryAfter(at) is null
            && Delay(int.MaxValue) > TimeSpan.Zero && Delay(int.MaxValue) < TimeSpan.MaxValue
            && Delay(1, TimeSpan.FromSeconds(-5)) > TimeSpan.Zero
            && Delay(1, TimeSpan.FromMinutes(10), 0.5) >= TimeSpan.FromMinutes(10)
            && limit.RetryAt(back) == back.AddHours(2) && limit.RetryAt(back.AddMinutes(121)) is null);
    }

    sealed class Handler : HttpMessageHandler
    {
        public List<string> Usage { get; } = [];
        public Func<string, HttpResponseMessage> Answer { get; set; } = _ => new(HttpStatusCode.OK);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri == "https://api.anthropic.com/api/oauth/profile") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var token = request.Headers.Authorization?.Parameter ?? "";
            Usage.Add(token);
            return Task.FromResult(Answer(token));
        }
    }

    static async Task Service(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "limit-home");
        var locations = DataLocations.Resolve(home, Path.Combine(root, "limit-roaming"), Path.Combine(root, "limit-local"), null, "");
        Directory.CreateDirectory(locations.ClaudeHome);
        var credentials = Path.Combine(locations.ClaudeHome, ".credentials.json");
        var profile = Path.Combine(locations.ClaudeHome, ".claude.json");
        void SignIn(string token, string account)
        {
            File.WriteAllText(credentials, JsonSerializer.Serialize(new { claudeAiOauth = new { accessToken = token, subscriptionType = "max" } }));
            File.WriteAllText(profile, JsonSerializer.Serialize(new { oauthAccount = new { accountUuid = account } }));
        }
        SignIn("token-a", "account-a");
        var cache = Path.Combine(root, "limit-cache", ClaudeQuotaCache.FileName);
        var settings = new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Claude }] };
        var start = new DateTimeOffset(new DateTime(2026, 10, 20, 10, 0, 0, DateTimeKind.Local));
        var clock = start;
        string Body(int used) => JsonSerializer.Serialize(new
        {
            five_hour = new { utilization = used, resets_at = start.AddHours(4) },
            seven_day = new { utilization = used + 20, resets_at = start.AddDays(5) }
        });
        string Hm(DateTimeOffset time) => time.LocalDateTime.ToString("HH:mm");
        var desktop = new ClaudeFixtureSources { State = new(false, []) };
        double added = 0;

        using var handler = new Handler();
        using var http = new HttpClient(handler);
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            Task<ProviderSnapshot> Read() => service.RefreshAsync(settings).ContinueWith(task => task.Result.Single());
            handler.Answer = _ => new(HttpStatusCode.OK) { Content = new StringContent(Body(12)) };
            var online = await Read();
            var kept = File.ReadAllBytes(cache);
            clock = start.AddMinutes(1);
            handler.Answer = _ => Limited("600");
            var limited = await Read();
            var retryAt = clock.AddSeconds(600);
            int requests = handler.Usage.Count;
            clock = start.AddMinutes(5);
            var paused = await Read();
            await Read(); // manual refresh during pause
            bool heldDuringPause = File.ReadAllBytes(cache).SequenceEqual(kept) && handler.Usage.Count == requests && paused.IsStale && paused.Quotas.Count == 2 && paused.Status.Contains(Hm(retryAt));
            clock = start.AddMinutes(12);
            handler.Answer = _ => new(HttpStatusCode.OK) { Content = new StringContent(Body(30)) };
            var resumed = await Read();
            clock = start.AddMinutes(13);
            await Read();
            check("429 Retry-After preserves stale reading without rewriting cache, suppresses scheduled/manual requests, and clears on success",
                online.LiveQuota && !online.IsStale
                && limited.IsStale && limited.QuotaTime == start && limited.StatusLabel == "稍后重试" && limited.Status.Contains(Hm(retryAt))
                && heldDuringPause && !resumed.IsStale && resumed.Quotas.Single(q => q.Minutes == 300).UsedPercent == 30 && handler.Usage.Count == requests + 2);
        }

        // Exponential backoff without Retry-After and reset after success.
        File.Delete(cache); handler.Usage.Clear();
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            Task<ProviderSnapshot> Read() => service.RefreshAsync(settings).ContinueWith(task => task.Result.Single());
            async Task<int> Asked(double minutes) { clock = start.AddMinutes(minutes); var before = handler.Usage.Count; await Read(); return handler.Usage.Count - before; }
            handler.Answer = _ => Limited(null);
            var asked = new[] { await Asked(0), await Asked(1), await Asked(2), await Asked(5), await Asked(6), await Asked(13), await Asked(14) };
            var noCache = (await service.RefreshAsync(settings)).Single();
            handler.Answer = _ => new(HttpStatusCode.OK) { Content = new StringContent(Body(12)) };
            var recovered = await Asked(30);
            handler.Answer = _ => Limited(null);
            var afterSuccess = new[] { await Asked(31), await Asked(32), await Asked(33) };
            check("Without Retry-After 429 backoff grows exponentially, shows empty without cache, and resets after success",
                asked.SequenceEqual([1, 0, 1, 0, 1, 0, 1]) && !noCache.LiveQuota && noCache.Quotas.Count == 0
                && recovered == 1 && afterSuccess.SequenceEqual([1, 0, 1]));
        }

        // Restart during 429 restores account-bound cache and isolates other accounts.
        File.Delete(cache); handler.Usage.Clear(); clock = start;
        using (var before = new UsageService(desktop, locations, http, () => clock, quotaCache: cache))
        {
            handler.Answer = _ => new(HttpStatusCode.OK) { Content = new StringContent(Body(12)) };
            await before.RefreshAsync(settings);
        }
        handler.Answer = _ => Limited("900");
        clock = start.AddMinutes(20);
        ProviderSnapshot shownAfterRestart;
        using (var after = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
            shownAfterRestart = (await after.RefreshAsync(settings)).Single();
        SignIn("token-b", "account-b");
        ProviderSnapshot otherAccount;
        int beforeOther = handler.Usage.Count;
        using (var other = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
            otherAccount = (await other.RefreshAsync(settings)).Single();
        SignIn("token-a", "account-a");
        check("Restart under 429 restores cached quota for the same account only and does not leak to another account",
            shownAfterRestart.LiveQuota && shownAfterRestart.IsStale && shownAfterRestart.QuotaTime == start
            && shownAfterRestart.Status.Contains(Hm(clock.AddSeconds(900)))
            && !otherAccount.LiveQuota && otherAccount.Quotas.Count == 0 && handler.Usage.Count == beforeOther + 1);

        // Retry-After counted from response arrival (slow request), 2-hour Retry-After kept, multi-year Retry-After rejected.
        File.Delete(cache);
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            async Task<int> Asked(DateTimeOffset at) { clock = at; var before = handler.Usage.Count; await service.RefreshAsync(settings); return handler.Usage.Count - before; }
            var round = start.AddDays(10);
            handler.Answer = _ => { clock = clock.AddSeconds(10); return Limited("60"); };
            int sent = await Asked(round);
            var arrival = round.AddSeconds(10);
            int heldUntilEnd = await Asked(arrival.AddSeconds(59));
            handler.Answer = _ => { clock = clock.AddSeconds(10); return Limited("7200"); };
            int after60 = await Asked(arrival.AddSeconds(60));
            var twoHours = clock;
            int heldTwoHours = await Asked(twoHours.AddMinutes(119));
            int resumedAfter = await Asked(twoHours.AddMinutes(121));
            check("Retry-After counts from response arrival and preserves multi-hour waits",
                sent == 1 && heldUntilEnd == 0 && after60 == 1 && heldTwoHours == 0 && resumedAfter == 1);
        }
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            async Task<int> Asked(DateTimeOffset at) { clock = at; var before = handler.Usage.Count; await service.RefreshAsync(settings); return handler.Usage.Count - before; }
            handler.Answer = _ => Limited(DateTimeOffset.UtcNow.AddYears(5).ToString("R"));
            var late = start.AddDays(20);
            check("Absurd Retry-After years in the future falls back to normal backoff growth",
                await Asked(late) == 1 && await Asked(late.AddMinutes(1)) == 0 && await Asked(late.AddMinutes(3)) == 1);
        }

        // Per-account/per-token pause isolation and refused-token-before-limited-token behavior.
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            async Task<int> Asked() { var before = handler.Usage.Count; await service.RefreshAsync(settings); return handler.Usage.Count - before; }
            handler.Answer = _ => Limited("1800");
            int firstAsk = await Asked(); clock = clock.AddMinutes(1);
            int held = await Asked();
            SignIn("token-b", "account-b"); int otherAsk = await Asked();
            SignIn("token-a", "account-a"); int back = await Asked();
            SignIn("token-a2", "account-a"); int newToken = await Asked();
            check("Rate-limit pauses are scoped per account and token",
                firstAsk == 1 && held == 0 && otherAsk == 1 && back == 0 && newToken == 1);
        }
        File.Delete(credentials); File.Delete(profile);
        desktop.State = new(true, [new("token-old", "max", ClaudeSignIn.Desktop, "account-d"), new("token-new", "max", ClaudeSignIn.Desktop, "account-d")]);
        using (var service = new UsageService(desktop, locations, http, () => clock, jitter: () => added))
        {
            handler.Answer = token => token == "token-old" ? new(HttpStatusCode.Unauthorized) : Limited("1800");
            clock = start.AddDays(2); handler.Usage.Clear();
            await service.RefreshAsync(settings); var firstRound = handler.Usage.ToList();
            handler.Usage.Clear(); clock = clock.AddMinutes(1);
            await service.RefreshAsync(settings);
            check("Refused Desktop token before a rate-limited one does not lift the pause",
                firstRound.SequenceEqual(["token-old", "token-new"]) && handler.Usage.SequenceEqual(["token-old"]));
        }
        desktop.State = new(false, []); SignIn("token-a", "account-a");

        // Non-429 errors never pause; clock step-back caps pause; overlapping refreshes deduplicate; corrupt cache safe.
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            var counts = new List<int>();
            foreach (var answer in new Func<string, HttpResponseMessage>[] { _ => new(HttpStatusCode.ServiceUnavailable), _ => throw new TaskCanceledException("timeout"), _ => new(HttpStatusCode.OK) { Content = new StringContent("not json") } })
            {
                handler.Answer = answer; clock = clock.AddMinutes(1);
                int before = handler.Usage.Count; await service.RefreshAsync(settings); await service.RefreshAsync(settings);
                counts.Add(handler.Usage.Count - before);
            }
            check("Server errors, timeouts, and invalid JSON do not trigger rate-limit pause", counts.SequenceEqual([2, 2, 2]));
        }
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            handler.Answer = _ => Limited("3600"); clock = start.AddDays(1); await service.RefreshAsync(settings);
            int asked = handler.Usage.Count;
            clock = start.AddDays(-1); await service.RefreshAsync(settings);
            bool held = handler.Usage.Count == asked;
            clock = start.AddDays(-1).AddHours(2); await service.RefreshAsync(settings);
            check("Clock step-back while paused cuts wait to the decided pause duration", held && handler.Usage.Count == asked + 1);
        }
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            clock = start.AddDays(3); handler.Answer = _ => Limited(null);
            int asked = handler.Usage.Count;
            await Task.WhenAll(service.RefreshAsync(settings), service.RefreshAsync(settings), service.RefreshAsync(settings));
            check("Overlapping refreshes send a single request while rate limited", handler.Usage.Count == asked + 1);
        }
        File.WriteAllText(cache, "{ damaged");
        using (var service = new UsageService(desktop, locations, http, () => clock, quotaCache: cache, jitter: () => added))
        {
            clock = start.AddDays(4); handler.Answer = _ => Limited(null);
            var shown = (await service.RefreshAsync(settings)).Single();
            var aged = ClaudeQuotaCache.Serialize(new ClaudeQuotaSnapshot(start, "Max 5x", "", "", [new("5 小时额度", 12, start.AddHours(4), 300), new("每周额度", 40, start.AddDays(5), 10080)]),
                "account-a", ClaudeSignIn.Code, ClaudePlanOrigin.Account);
            check("Corrupt cache still pauses cleanly, and cache Parse enforces MaxAge and window resets",
                !shown.LiveQuota && shown.Quotas.Count == 0 && shown.Status.Contains("后自动重试")
                && ClaudeQuotaCache.Parse(aged, start.AddHours(5), "account-a") is { Quotas: [{ Label: "每周额度" }] }
                && ClaudeQuotaCache.Parse(aged, start + ClaudeQuotaCache.MaxAge + TimeSpan.FromMinutes(1), "account-a") is null
                && ClaudeQuotaCache.Parse(aged, start.AddDays(6), "account-a") is null);
        }
    }
}
