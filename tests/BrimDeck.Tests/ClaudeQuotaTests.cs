using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Core;

internal static class ClaudeQuotaTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var now = DateTimeOffset.Now;
        var locations = DataLocations.Resolve(Path.Combine(root, "home"), Path.Combine(root, "roaming"), Path.Combine(root, "local"), null, "");
        var relocated = DataLocations.Resolve(root, root, root, Path.Combine(root, "custom-claude"), Path.Combine(root, "custom-codex"));
        var classicProfile = Path.Combine(locations.Roaming, "Claude");
        var storeProfile = Path.Combine(locations.Local, "Packages", "Claude_testfamily", "LocalCache", "Roaming", "Claude");
        Directory.CreateDirectory(classicProfile); Directory.CreateDirectory(storeProfile);
        Directory.CreateDirectory(Path.Combine(locations.Local, "Packages", "Unrelated_testfamily", "LocalCache", "Roaming", "Claude"));
        var movedProfile = Path.Combine(locations.Local, "Claude-Data", "claude_testfamily");
        Directory.CreateDirectory(movedProfile);
        Directory.CreateDirectory(Path.Combine(locations.Local, "Claude-Data", "claude_unwritten"));
        File.WriteAllText(Path.Combine(movedProfile, "config.json"), "{}");
        bool discoveredMoved = locations.ClaudeDesktopProfiles() is { Count: 3 } withMoved && withMoved[0] == movedProfile && withMoved.Contains(storeProfile);
        File.WriteAllText(Path.Combine(storeProfile, ".user-data-left.claude_testfamily"), "");
        bool skippedLeft = locations.ClaudeDesktopProfiles() is { Count: 2 } afterMove && !afterMove.Contains(storeProfile) && afterMove[0] == movedProfile;
        File.WriteAllText(Path.Combine(storeProfile, "config.json"), "{}");
        bool keptShared = locations.ClaudeDesktopProfiles() is { Count: 3 } shared && shared.Contains(storeProfile);
        File.Delete(Path.Combine(storeProfile, "config.json"));
        var publisherStoreProfile = Path.Combine(locations.Local, "Packages", "AnthropicPBC.Claude_fnn82j28hfe8t", "LocalCache", "Roaming", "Claude");
        Directory.CreateDirectory(publisherStoreProfile);
        File.WriteAllText(Path.Combine(publisherStoreProfile, "config.json"), "{}");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(publisherStoreProfile)!, ".user-data-leaving.anthropicpbc.claude_fnn82j28hfe8t"), "");
        check("Claude profile discovery honors env overrides, Claude-Data priority, migration markers, and publisher Store folders",
            relocated.ClaudeHome.EndsWith("custom-claude") && relocated.CodexHome.EndsWith("custom-codex")
            && discoveredMoved && skippedLeft && keptShared
            && locations.ClaudeDesktopProfiles() is { Count: 3 } withPub && withPub.Contains(publisherStoreProfile));

        object CachedToken(string token, long expires) => new { token, expiresAt = expires, subscriptionType = "max", rateLimitTier = "default_claude_max_20x" };
        string CacheKey(string account, string scope, string host = "https://api.anthropic.com") => $"acct:{account}|client:org:{host}:{scope}";
        var future = now.AddHours(1).ToUnixTimeMilliseconds();
        var cacheFixture = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            [CacheKey("current", "user:inference user:profile")] = CachedToken("test-inference", future),
            [CacheKey("current", "user:profile")] = CachedToken("test-profile", future),
            [CacheKey("previous", "user:profile")] = CachedToken("test-other-account", future),
            [CacheKey("current", "user:profile", "https://example.invalid")] = CachedToken("test-other-host", future),
            [CacheKey("current", "user:inference")] = CachedToken("test-no-profile", future),
            [CacheKey("current", "user:profile expired")] = CachedToken("test-expired", now.AddSeconds(-1).ToUnixTimeMilliseconds()),
            [CacheKey("current", "user:profile cleared")] = null
        });
        var desktopCredentials = ClaudeDesktopCache.Parse(cacheFixture, "current", now);
        check("Desktop cache filters active account, host, expiry, profile scope, and redacts tokens in ToString",
            desktopCredentials.Count == 2 && desktopCredentials[0].Token == "test-profile"
            && ClaudeDesktopCache.Parse(cacheFixture, "", now).Count == 0
            && !desktopCredentials[0].ToString()!.Contains("test-profile"));

        var desktopFixture = new ClaudeFixtureSources { State = new(true, desktopCredentials) };
        var usageClock = now;
        using var quotaHandler = new ClaudeQuotaHandler();
        using var quotaClient = new HttpClient(quotaHandler);
        using var service = new UsageService(desktopFixture, locations, quotaClient, () => usageClock);
        Task<List<ProviderSnapshot>> Refresh(DeckSettings settings, CancellationToken ct = default) { usageClock = usageClock.AddSeconds(60); return service.RefreshAsync(settings, ct); }
        var onlyClaude = ClaudeSettings();

        // Desktop-only, CLI rejected/corrupt fallback to Desktop.
        var desktopOnly = (await Refresh(onlyClaude)).Single();
        Directory.CreateDirectory(locations.ClaudeHome);
        var credentialPath = Path.Combine(locations.ClaudeHome, ".credentials.json");
        File.WriteAllText(credentialPath, """{"claudeAiOauth":{"accessToken":"test-rejected","subscriptionType":"pro"}}""");
        var rejectedFallback = (await Refresh(onlyClaude)).Single();
        File.WriteAllText(credentialPath, "broken");
        var corruptFallback = (await Refresh(onlyClaude)).Single();
        check("Desktop-only connects, and rejected or corrupt CLI credentials fall back to Desktop",
            desktopOnly.LiveQuota && desktopOnly.Quotas.Count == 2 && desktopOnly.Plan == "Ultra"
            && desktopOnly.Quotas.Single(q => q.Minutes == 300).UsedPercent == 9 && desktopOnly.Quotas.All(q => q.ResetAt is not null)
            && quotaHandler.Rejected == 1 && rejectedFallback.LiveQuota && rejectedFallback.Plan == "Ultra" && corruptFallback.LiveQuota);

        // CLI-only plan precedence (account endpoint > local .claude.json > token) + PlanParser rules + CLI does not touch Desktop.
        File.WriteAllText(credentialPath, """{"claudeAiOauth":{"accessToken":"test-code","subscriptionType":"pro"}}""");
        desktopFixture.State = new(false, []);
        quotaHandler.Requests.Clear();
        var cliOnly = (await Refresh(onlyClaude)).Single();
        var profilePath = Path.Combine(locations.ClaudeHome, ".claude.json");
        File.WriteAllText(profilePath, """{"oauthAccount":{"organizationRateLimitTier":"default_claude_max_20x"}}""");
        var fromProfile = (await Refresh(onlyClaude)).Single();
        quotaHandler.Profile = """{"organization":{"organization_type":"claude_max","rate_limit_tier":"default_claude_max_5x"}}""";
        var fromEndpoint = (await Refresh(onlyClaude)).Single();
        quotaHandler.Profile = null; File.Delete(profilePath);
        var readCalls = desktopFixture.ReadCalls;
        desktopFixture.ReadFailure = new IOException("Test desktop cache unavailable");
        var cliNoDesktop = (await Refresh(onlyClaude)).Single();
        desktopFixture.ReadFailure = null; desktopFixture.State = new(true, desktopCredentials);
        check("CLI connects independently and resolves plan precedence (account endpoint > local record > token)",
            cliOnly.LiveQuota && cliOnly.Plan == "pro" && fromProfile.Plan == "Ultra" && fromEndpoint.Plan == "Max"
            && cliNoDesktop.LiveQuota && desktopFixture.ReadCalls == readCalls);

        check("PlanParser resolves Claude tiers, display names, Team seats, and local profiles",
            PlanParser.ClaudeOrganization(Json("""{"organization":{"organization_type":"claude_pro"}}""")) == "Pro"
            && PlanParser.ClaudeOrganization(Json("""{"organization":{"organization_type":"claude_max","rate_limit_tier":"default_claude_max_20x","plan_display_name":" Ultra "}}""")) == "Ultra"
            && PlanParser.ClaudeOrganization(Json("""{"organization":{"organization_type":"claude_max","rate_limit_tier":"default_claude_max_20x","plan_display_name":" "}}""")) == "Ultra"
            && PlanParser.ClaudeOrganization(Json("""{"organization":{"organization_type":"claude_team","rate_limit_tier":"default_claude_max_5x","seat_tier":"team_tier_1","plan_display_name":"Team"}}""")) == "Team Premium"
            && PlanParser.ClaudeOrganization(Json("""{"organization":{"organization_type":"claude_team","rate_limit_tier":"default_raven","seat_tier":"team_standard"}}""")) == "Team Standard"
            && PlanParser.ClaudeTier("default_claude_max_20x", "max") == "Ultra" && PlanParser.ClaudeTier("default_claude_max_5x", "max") == "Max"
            && PlanParser.ClaudeProfile(Json("""{"oauthAccount":{"organizationType":"claude_team","organizationRateLimitTier":"default_raven","userRateLimitTier":"default_claude_max_5x","seatTier":"team_tier_1"}}""")) == "Team Premium"
            && PlanParser.ClaudeProfile(Json("""{"oauthAccount":{"organizationType":"claude_pro","organizationRateLimitTier":"default_claude_ai"}}""")) == "Pro");

        // CLI faults (timeout, malformed, 429) fall back to one Desktop request.
        bool allFaultsFellBack = true;
        foreach (var fault in new[] { "timeout", "malformed", "limited" })
        {
            quotaHandler.Requests.Clear();
            quotaHandler.Override = (token, _) => token != "test-code" ? null : fault switch
            {
                "timeout" => throw new TaskCanceledException("Test timeout"),
                "malformed" => new(System.Net.HttpStatusCode.OK) { Content = new StringContent("invalid json") },
                _ => new(System.Net.HttpStatusCode.TooManyRequests)
            };
            var fallback = (await Refresh(onlyClaude)).Single();
            allFaultsFellBack &= fallback.LiveQuota && fallback.Quotas.Count == 2 && fallback.Plan == "Ultra"
                && quotaHandler.Requests.SequenceEqual(["test-code", "test-profile"]);
        }
        check("CLI timeout, malformed, and 429 failures fall back to Desktop once", allFaultsFellBack);

        // Refresh cadence, transient failure retention, 429 scope cap, 401 clears quota, shared token dedup, cancellation, unreadable/missing Desktop.
        quotaHandler.Override = null; quotaHandler.Requests.Clear();
        var freshRun = (await Refresh(onlyClaude)).Single();
        var manualRun = (await service.RefreshAsync(onlyClaude)).Single();
        var previousTime = manualRun.QuotaTime;
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.ServiceUnavailable);
        quotaHandler.Profile = """{"organization":{"organization_type":"claude_max","rate_limit_tier":"default_claude_max_20x"}}""";
        quotaHandler.Requests.Clear();
        var transient = (await Refresh(onlyClaude)).Single();
        quotaHandler.Profile = null;
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.TooManyRequests);
        quotaHandler.Requests.Clear();
        var limitedScope = (await Refresh(onlyClaude)).Single();
        usageClock = usageClock.AddHours(2);
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.Unauthorized);
        var unauthorized = (await Refresh(onlyClaude)).Single();
        using var cold = new UsageService(desktopFixture, locations, quotaClient, () => usageClock);
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.ServiceUnavailable);
        quotaHandler.Requests.Clear();
        var coldFail = (await cold.RefreshAsync(onlyClaude)).Single();
        check("Transient failures preserve quota while updating plan, 429 caps scopes, 401 drops quota, and cold failure stays empty",
            freshRun.LiveQuota && manualRun.LiveQuota && transient.LiveQuota && transient.QuotaTime == previousTime && transient.Plan == "Ultra"
            && limitedScope.Quotas.Count == 2 && quotaHandler.Requests.Count == 2
            && !unauthorized.LiveQuota && unauthorized.Quotas.Count == 0
            && !coldFail.LiveQuota && coldFail.Quotas.Count == 0);

        desktopFixture.State = new(true, [new("test-code", "pro", ClaudeSignIn.Desktop), desktopCredentials[0]]);
        quotaHandler.Override = (token, _) => token == "test-code" ? new(System.Net.HttpStatusCode.Unauthorized) : null;
        quotaHandler.Requests.Clear();
        var deduped = (await Refresh(onlyClaude)).Single();
        bool dedupedOnce = deduped.LiveQuota && quotaHandler.Requests.SequenceEqual(["test-code", "test-profile"]);
        desktopFixture.State = new(true, desktopCredentials);
        bool cancelledPropagated = false;
        using (var cts = new CancellationTokenSource())
        {
            readCalls = desktopFixture.ReadCalls;
            quotaHandler.Override = (_, ct) => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return null; };
            try { await Refresh(onlyClaude, cts.Token); } catch (OperationCanceledException) { cancelledPropagated = true; }
        }
        bool cancelSkippedDesktop = cancelledPropagated && desktopFixture.ReadCalls == readCalls;
        quotaHandler.Override = null; File.Delete(credentialPath);
        desktopFixture.State = new(true, [], true);
        var unreadableDesktop = (await Refresh(onlyClaude)).Single();
        desktopFixture.State = new(true, []);
        var waitingLogin = (await Refresh(onlyClaude)).Single();
        check("Shared CLI/Desktop token queried once, cancellation halts fallback, and unreadable/empty Desktop report distinct states",
            dedupedOnce && cancelSkippedDesktop
            && !unreadableDesktop.LiveQuota && unreadableDesktop.StatusLabel == "读取失败"
            && !waitingLogin.LiveQuota && waitingLogin.StatusLabel == "等待登录");

        // Desktop local history fallback on 429 + online replacement + newer local sample override.
        desktopFixture.State = new(true, desktopCredentials);
        var historyPath = Path.Combine(classicProfile, "plan-usage-history.json");
        string History(DateTimeOffset time, int fiveHour, int sevenDay) => JsonSerializer.Serialize(new { version = 2, samples = new[] {
            new { t = time.AddMinutes(-30).ToUnixTimeMilliseconds(), org = "org", u = new { fh = 60, sd = 50 } },
            new { t = time.ToUnixTimeMilliseconds(), org = "org", u = new { fh = fiveHour, sd = sevenDay } } } });
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.TooManyRequests);
        File.WriteAllText(historyPath, History(usageClock.AddMinutes(2), 37, 7));
        var fromHistory = (await Refresh(onlyClaude)).Single();
        quotaHandler.Override = null; usageClock = usageClock.AddHours(2);
        var backOnline = (await Refresh(onlyClaude)).Single();
        var readingTime = backOnline.QuotaTime;
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.TooManyRequests);
        File.WriteAllText(historyPath, History(usageClock.AddMinutes(2), 41, 8));
        var newerHistory = (await Refresh(onlyClaude)).Single();
        check("Desktop local history backs up 429s, yields to online reads, and supersedes older readings while keeping reset times",
            ClaudeUsageHistory.Parse(Json(History(now, 37, 7))) is { FiveHour: 37, SevenDay: 7 }
            && fromHistory.LiveQuota && fromHistory.Quotas.Single(q => q.Minutes == 300).UsedPercent == 37
            && backOnline.LiveQuota && backOnline.Quotas.Single(q => q.Minutes == 300).UsedPercent == 9
            && newerHistory.Quotas.Single(q => q.Minutes == 300).UsedPercent == 41 && newerHistory.Quotas.Single(q => q.Minutes == 10080).ResetAt is not null && newerHistory.QuotaTime > readingTime);

        // On-disk ClaudeQuotaCache: security/privacy, restart recovery, account isolation, 401 removal, Parse edge cases, localization, write throttle.
        var quotaFile = Path.Combine(root, "claude-quota-cache", ClaudeQuotaCache.FileName);
        string Fable(DateTimeOffset reset) => JsonSerializer.Serialize(new
        {
            five_hour = new { utilization = 12, resets_at = reset.AddDays(-3).AddHours(4) },
            seven_day = new { utilization = 30, resets_at = reset },
            limits = new[] { new { kind = "weekly_scoped", group = "weekly", percent = 44, resets_at = reset, scope = new { model = new { display_name = "Fable" } } } }
        });
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(Fable(usageClock.AddDays(3))) };
        using (var beforeRestart = new UsageService(desktopFixture, locations, quotaClient, () => usageClock, quotaCache: quotaFile))
            await beforeRestart.RefreshAsync(onlyClaude);
        var cacheText = File.ReadAllText(quotaFile);
        check("On-disk Claude quota cache stores per-model quota without tokens, raw account id, or localized copy",
            File.Exists(quotaFile) && !cacheText.Contains("test-code") && !cacheText.Contains("test-profile") && !cacheText.Contains("test-inference")
            && !cacheText.Contains("accessToken", StringComparison.OrdinalIgnoreCase) && !cacheText.Contains("current")
            && cacheText.Contains(ClaudeQuotaCache.AccountHash("current")) && !cacheText.Contains("账户配额"));

        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.TooManyRequests);
        File.WriteAllText(historyPath, History(usageClock.AddMinutes(10), 41, 8));
        desktopFixture.State = new(true, ClaudeDesktopCache.Parse(cacheFixture, "previous", now));
        ProviderSnapshot switchedAccount;
        using (var switched = new UsageService(desktopFixture, locations, quotaClient, () => usageClock.AddMinutes(5), quotaCache: quotaFile))
            switchedAccount = (await switched.RefreshAsync(onlyClaude)).Single();
        desktopFixture.State = new(true, desktopCredentials);
        var restartedAt = usageClock.AddMinutes(5);
        ProviderSnapshot restartedLimited, unreadableMoment, recoveredMoment;
        bool deletedOn401;
        using (var restarted = new UsageService(desktopFixture, locations, quotaClient, () => restartedAt, quotaCache: quotaFile))
        {
            restartedLimited = (await restarted.RefreshAsync(onlyClaude)).Single();
            desktopFixture.State = new(true, [], true);
            unreadableMoment = (await restarted.RefreshAsync(onlyClaude)).Single();
            desktopFixture.State = new(true, desktopCredentials);
            recoveredMoment = (await restarted.RefreshAsync(onlyClaude)).Single();
            restartedAt = restartedAt.AddHours(2);
            quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.Unauthorized);
            await restarted.RefreshAsync(onlyClaude);
            deletedOn401 = !File.Exists(quotaFile);
        }
        check("Restarted 429 carries over per-model quota with newer local 5h/7d, isolates accounts, survives brief sign-in outage, and deletes on 401",
            !switchedAccount.Quotas.Any(q => q.Label == "Fable 每周")
            && restartedLimited.LiveQuota && restartedLimited.Quotas.Any(q => q.Label == "Fable 每周" && q.UsedPercent == 44)
            && restartedLimited.Quotas.Single(q => q.Minutes == 300).UsedPercent == 41
            && !unreadableMoment.LiveQuota && recoveredMoment.Quotas.Any(q => q.Label == "Fable 每周" && q.UsedPercent == 44)
            && deletedOn401);

        var keptReading = new ClaudeQuotaSnapshot(usageClock, "Max 20x", "Claude 账户", "Claude Code", [new("Fable 每周", 44, usageClock.AddDays(2), 10080), new("5 小时额度", 12, usageClock.AddHours(2), 300)]);
        var keptText = ClaudeQuotaCache.Serialize(keptReading, "current", ClaudeSignIn.Code, ClaudePlanOrigin.Account);
        ClaudeQuotaSnapshot? readInEnglish;
        Loc.Use(Loc.English);
        try { readInEnglish = ClaudeQuotaCache.Parse(keptText, usageClock.AddMinutes(1), "current"); }
        finally { Loc.Use(Loc.Chinese); }
        check("ClaudeQuotaCache.Parse enforces reset/age/future/account/legacy boundaries and localizes source labels",
            ClaudeQuotaCache.Parse(keptText, usageClock.AddMinutes(1), "current") is { Plan: "Max 20x", Quotas.Count: 2, Source: "Claude Code · 账户配额" }
            && readInEnglish is { Source: "Claude Code · account quota", PlanSource: "Claude account" }
            && ClaudeQuotaCache.Parse(keptText, usageClock.AddHours(3), "current") is { Quotas: [{ Label: "Fable 每周" }] }
            && ClaudeQuotaCache.Parse(keptText, usageClock.AddDays(8), "current") is null
            && ClaudeQuotaCache.Parse(keptText, usageClock.AddHours(-1), "current") is null
            && ClaudeQuotaCache.Parse("{ not json", usageClock, "current") is null
            && ClaudeQuotaCache.Parse(keptText, usageClock.AddMinutes(1), "previous") is null
            && ClaudeQuotaCache.Parse(keptText, usageClock.AddMinutes(1), "") is null
            && ClaudeQuotaCache.Parse(JsonSerializer.Serialize(keptReading), usageClock.AddMinutes(1), "current") is null);

        File.WriteAllText(credentialPath, """{"claudeAiOauth":{"accessToken":"test-code","subscriptionType":"pro"}}""");
        File.WriteAllText(profilePath, """{"oauthAccount":{"accountUuid":"code-account"}}""");
        quotaHandler.Override = (_, _) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(Fable(usageClock.AddDays(3))) };
        using (var codeSignIn = new UsageService(desktopFixture, locations, quotaClient, () => usageClock, quotaCache: quotaFile))
            await codeSignIn.RefreshAsync(onlyClaude);
        bool boundToCodeAccount = File.ReadAllText(quotaFile).Contains(ClaudeQuotaCache.AccountHash("code-account"));
        File.Delete(credentialPath); File.Delete(profilePath); File.Delete(quotaFile);
        var cacheClock = usageClock;
        DateTimeOffset? firstKept, atFive, atTwelve;
        using (var steady = new UsageService(desktopFixture, locations, quotaClient, () => cacheClock, quotaCache: quotaFile))
        {
            DateTimeOffset? KeptTime() => ClaudeQuotaCache.Load(quotaFile, cacheClock, "current", "org")?.Time;
            await steady.RefreshAsync(onlyClaude); firstKept = KeptTime();
            cacheClock = usageClock.AddMinutes(5); await steady.RefreshAsync(onlyClaude); atFive = KeptTime();
            cacheClock = usageClock.AddMinutes(12); await steady.RefreshAsync(onlyClaude); atTwelve = KeptTime();
        }
        File.Delete(quotaFile); quotaHandler.Override = null;
        check("Claude Code cache binds to accountUuid and throttles steady-state disk rewrites to 10 minutes",
            boundToCodeAccount && firstKept == usageClock && atFive == usageClock && atTwelve == usageClock.AddMinutes(12));

        // Multi-organization (personal + Team seat): ordering, per-org disk cache, partial failure retention & status.
        object Seat(string token, string subscription, string tier) => new { token, expiresAt = future, subscriptionType = subscription, rateLimitTier = tier };
        var seatCredentials = ClaudeDesktopCache.Parse(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["acct:current|client:org-team:https://api.anthropic.com:user:profile"] = Seat("test-team", "team", "default_claude_max_5x"),
            ["acct:current|client:org-pro:https://api.anthropic.com:user:profile"] = Seat("test-pro", "pro", "default_claude_ai")
        }), "current", now);
        string Usage(int fiveHour, int weekly, int? fable = null) => JsonSerializer.Serialize(new
        {
            five_hour = new { utilization = fiveHour, resets_at = usageClock.AddHours(3) },
            seven_day = new { utilization = weekly, resets_at = usageClock.AddDays(3) },
            limits = fable is { } share ? new object[] { new { kind = "weekly_scoped", group = "weekly", percent = share, resets_at = usageClock.AddDays(3), scope = new { model = new { display_name = "Fable" } } } } : []
        });
        desktopFixture.State = new(true, seatCredentials);
        File.WriteAllText(profilePath, """{"oauthAccount":{"accountUuid":"current","organizationUuid":"org-team","organizationType":"claude_team","seatTier":"team_tier_1"}}""");
        quotaHandler.Override = (token, _) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(token == "test-team" ? Usage(4, 1, 0) : Usage(20, 30)) };
        using (var seatsService = new UsageService(desktopFixture, locations, quotaClient, () => usageClock, quotaCache: quotaFile))
        {
            var statsOnly = (await seatsService.RefreshAsync(new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Claude, QuotaOnline = false }] }))
                .Single(s => !s.Configurations.Contains(ProviderCatalog.LocalQuota));
            var both = (await seatsService.RefreshAsync(onlyClaude)).Single();
            quotaHandler.Override = (token, _) => token == "test-team" ? new(System.Net.HttpStatusCode.ServiceUnavailable) : new(System.Net.HttpStatusCode.OK) { Content = new StringContent(Usage(21, 30)) };
            var held = (await seatsService.RefreshAsync(onlyClaude)).Single();
            check("Multi-org account reads personal first, caches orgs separately, and holds failed org beside live org",
                seatCredentials.Count == 2 && statsOnly.Plan == "Team Premium"
                && both.LiveQuota && both.Plan == "Pro + Team Premium"
                && both.Quotas.Select(q => q.Label).SequenceEqual(["Pro · 5 小时额度", "Pro · 每周额度", "Team · 5 小时额度", "Team · 每周额度", "Team · Fable 每周"])
                && ClaudeQuotaCache.Load(quotaFile, usageClock, "current", "org-team") is { Quotas.Count: 3 }
                && ClaudeQuotaCache.Load(quotaFile, usageClock, "current", "org-pro") is { Quotas.Count: 2 }
                && held.Quotas.Count == 5 && held.Quotas.Single(q => q.Label == "Pro · 5 小时额度").UsedPercent == 21 && held.Quotas.Single(q => q.Label == "Team · 5 小时额度").UsedPercent == 4);
        }
        using (var withoutKept = new UsageService(desktopFixture, locations, quotaClient, () => usageClock))
        {
            var partial = (await withoutKept.RefreshAsync(onlyClaude)).Single();
            check("Uncached failed organization is reported while the other organization still displays",
                partial.LiveQuota && partial.Quotas.Count == 2 && partial.Quotas.All(q => q.Label.StartsWith("Pro · ", StringComparison.Ordinal)) && partial.Status.Contains("Team"));
        }
        File.Delete(profilePath); File.Delete(quotaFile);
        desktopFixture.State = new(true, desktopCredentials); quotaHandler.Override = null;

        // Online vs offline (QuotaOnline) rows: migration default, deduplication, mixed separation, statistics isolation, empty offline.
        var savedRow = JsonNode.Parse(JsonSerializer.Serialize(ClaudeSettings()))!.AsObject();
        foreach (var app in savedRow["Apps"]!.AsArray()) app!.AsObject().Remove("QuotaOnline");
        DeckSettings ClaudeRows(params bool[] online) => new() { Apps = online.Select(o => new AppEntry { Id = ProviderId.Claude, QuotaOnline = o }).ToList() };
        usageClock = usageClock.AddHours(2);
        quotaHandler.Requests.Clear(); await Refresh(ClaudeRows(true));
        int oneRowRequests = quotaHandler.Requests.Count;
        quotaHandler.Requests.Clear(); var twoOnline = await Refresh(ClaudeRows(true, true));
        bool twoOnlineShared = quotaHandler.Requests.Count == oneRowRequests && twoOnline.Count(s => s.Id == ProviderId.Claude) == 1;
        File.WriteAllText(historyPath, History(usageClock.AddMinutes(2), 44, 9));
        var bothLocal = ClaudeRows(false, false);
        quotaHandler.Requests.Clear(); readCalls = desktopFixture.ReadCalls;
        var localResults = await Refresh(bothLocal);
        var localColumns = DashboardUsage.Columns(bothLocal, localResults);
        bool localZeroNet = quotaHandler.Requests.Count == 0 && desktopFixture.ReadCalls == readCalls;
        var mixed = ClaudeRows(true, false);
        quotaHandler.Requests.Clear();
        var mixedSnapshots = await Refresh(mixed);
        var mixedColumns = DashboardUsage.Columns(mixed, mixedSnapshots);
        File.Delete(historyPath); quotaHandler.Requests.Clear();
        var emptyColumn = DashboardUsage.Columns(bothLocal, await Refresh(bothLocal))[0].Quota;
        check("Online/offline Claude rows default online, deduplicate per mode, keep stats off local-quota, and stay empty without history",
            new AppEntry().QuotaOnline && SettingsMigrations.Read(savedRow.ToJsonString()).Apps.Single().QuotaOnline
            && twoOnlineShared
            && localZeroNet && localResults.Count(s => s.Configurations.Contains(ProviderCatalog.LocalQuota)) == 1
            && localColumns.All(c => c.Quota is { LiveQuota: true, IsStale: true, StatusLabel: "本地记录" } && c.Quota.Quotas.Single(q => q.Minutes == 300).UsedPercent == 44)
            && !mixedColumns[0].Quota.IsStale && mixedColumns[0].Quota.Quotas.Single(q => q.Minutes == 300).UsedPercent == 9
            && mixedColumns[1].Quota.IsStale && mixedColumns[1].Quota.Quotas.Single(q => q.Minutes == 300).UsedPercent == 44
            && DashboardUsage.Statistics(mixed, mixedSnapshots).All(s => !s.Configurations.Contains(ProviderCatalog.LocalQuota))
            && !emptyColumn.LiveQuota && emptyColumn.Quotas.Count == 0 && emptyColumn.StatusLabel == "无本地记录" && quotaHandler.Requests.Count == 0);
    }

    private static DeckSettings ClaudeSettings() => new() { Apps = [new AppEntry { Id = ProviderId.Claude }] };
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
}

sealed class ClaudeFixtureSources : IDesktopSources
{
    public ClaudeDesktopState State { get; set; } = new(false, []);
    public Exception? ReadFailure { get; set; }
    public int ReadCalls { get; private set; }
    public ClaudeDesktopState ReadClaudeDesktop(DataLocations locations)
    { ReadCalls++; if (ReadFailure is not null) throw ReadFailure; return State; }
    public string? ReadCursorToken(string database) => null;
    public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
}

sealed class ClaudeQuotaHandler : HttpMessageHandler
{
    public int Rejected { get; private set; }
    public List<string> Requests { get; } = [];
    public Func<string, CancellationToken, HttpResponseMessage?>? Override { get; set; }
    // Body of the account endpoint; without it the endpoint answers 404 and is not counted in Requests.
    public string? Profile { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsoluteUri == "https://api.anthropic.com/api/oauth/profile")
            return Task.FromResult(Profile is null ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Profile) });
        if (request.RequestUri?.AbsoluteUri != "https://api.anthropic.com/api/oauth/usage" || !request.Headers.Contains("anthropic-beta"))
            throw new InvalidOperationException("Unexpected quota destination or headers");
        var token = request.Headers.Authorization?.Parameter ?? "";
        Requests.Add(token);
        if (Override?.Invoke(token, cancellationToken) is { } response) return Task.FromResult(response);
        if (token == "test-rejected")
        { Rejected++; return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)); }
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
        {
            five_hour = new { utilization = 9, resets_at = DateTimeOffset.UtcNow.AddHours(4) },
            seven_day = new { utilization = 4, resets_at = DateTimeOffset.UtcNow.AddDays(5) }
        })) });
    }
}
