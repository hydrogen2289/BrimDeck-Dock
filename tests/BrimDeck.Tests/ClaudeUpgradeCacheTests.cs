using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Core;

// Upgrade compatibility: Claude quota cache written by an earlier version (no Organization field) must still be claimed by the
// primary organization when rate-limited/offline right after upgrade, without being stolen or cleared by secondary organizations.
static class ClaudeUpgradeCacheTests
{
    private static readonly DateTimeOffset Start = new(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Local));

    private static string EarlierFile(string account)
    {
        var reading = new ClaudeQuotaSnapshot(Start, "Max 5x", "", "", [new Quota("5 小时额度", 34, Start.AddHours(3), 300), new Quota("每周额度", 61, Start.AddDays(3), 10080)]);
        var node = JsonNode.Parse(ClaudeQuotaCache.Serialize(reading, account, ClaudeSignIn.Code, ClaudePlanOrigin.Account))!.AsObject();
        node.Remove("Organization");
        return node.ToJsonString();
    }

    private sealed class Interface : HttpMessageHandler
    {
        public int Requests;
        public bool Answers;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (request.RequestUri?.AbsoluteUri == "https://api.anthropic.com/api/oauth/profile") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (!Answers) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                five_hour = new { utilization = 40, resets_at = Start.AddHours(4) }, seven_day = new { utilization = 70, resets_at = Start.AddDays(4) }
            })) });
        }
    }

    public static async Task Run(string root, Action<string, bool> check)
    {
        Pure(check);
        await Service(root, check);
    }

    static void Pure(Action<string, bool> check)
    {
        var earlier = EarlierFile("account-a");
        var saved = ClaudeQuotaCache.Serialize(new(Start, "Pro", "", "", [new Quota("每周额度", 5, null, 10080)]), "account-a", ClaudeSignIn.Code, ClaudePlanOrigin.Account, "org-personal");
        check("Claude upgrade cache: legacy file without Organization is claimed only by primary org of same account; org-scoped cache stays isolated",
            !earlier.Contains("Organization", StringComparison.Ordinal)
            && ClaudeQuotaCache.Parse(earlier, Start.AddMinutes(5), "account-a", "org-personal", earlierReading: true) is { Quotas.Count: 2, Plan: "Max 5x" }
            && ClaudeQuotaCache.Parse(earlier, Start.AddMinutes(5), "account-a", "org-team") is null
            && ClaudeQuotaCache.Parse(earlier, Start.AddMinutes(5), "account-b", "org-personal", earlierReading: true) is null
            && ClaudeQuotaCache.Parse(saved, Start.AddMinutes(5), "account-a", "org-personal") is { Plan: "Pro" }
            && ClaudeQuotaCache.Parse(saved, Start.AddMinutes(5), "account-a", "org-team", earlierReading: true) is null);

        var path = Path.Combine(Path.GetTempPath(), "brimdeck-upgrade-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, earlier);
            var team = new ClaudeQuotaSnapshot(Start.AddMinutes(1), "Team", "", "", [new Quota("每周额度", 9, null, 10080)]);
            ClaudeQuotaCache.Save(path, team, "account-a", ClaudeSignIn.Code, ClaudePlanOrigin.Account, "org-team", primary: false);
            bool keptAfterTeamSave = ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a", "org-personal", earlierReading: true) is { Plan: "Max 5x" };
            ClaudeQuotaCache.Delete(path, "org-team", primary: false);
            bool keptAfterTeamDelete = ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a", "org-personal", earlierReading: true) is { Plan: "Max 5x" }
                && ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a", "org-team") is null;
            var personal = new ClaudeQuotaSnapshot(Start.AddMinutes(2), "Max 5x", "", "", [new Quota("每周额度", 50, null, 10080)]);
            ClaudeQuotaCache.Save(path, personal, "account-a", ClaudeSignIn.Code, ClaudePlanOrigin.Account, "org-personal", primary: true);
            check("Claude upgrade cache: secondary org save/delete keeps legacy reading; primary org save replaces it",
                keptAfterTeamSave && keptAfterTeamDelete
                && !File.ReadAllText(path).Contains("\"Organization\":null", StringComparison.Ordinal)
                && ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a", "org-personal") is { Quotas.Count: 1 }
                && ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a", "org-team", earlierReading: true) is null);

            // Empty-organization "" treats legacy reading as its own for save and delete.
            File.WriteAllText(path, earlier);
            var unnamed = new ClaudeQuotaSnapshot(Start.AddMinutes(3), "Pro", "", "", [new Quota("每周额度", 12, null, 10080)]);
            ClaudeQuotaCache.Save(path, unnamed, "account-a", ClaudeSignIn.Code, ClaudePlanOrigin.Account);
            bool replacedEmpty = ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a") is { Plan: "Pro" }
                && !File.ReadAllText(path).Contains("\"Organization\":null", StringComparison.Ordinal);
            File.WriteAllText(path, earlier);
            ClaudeQuotaCache.Delete(path, "");
            check("Claude upgrade cache: empty-organization save replaces and delete removes the legacy reading",
                replacedEmpty && ClaudeQuotaCache.Load(path, Start.AddMinutes(5), "account-a") is null);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    static async Task Service(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "upgrade-cache-home");
        var locations = DataLocations.Resolve(home, Path.Combine(root, "upgrade-cache-roaming"), Path.Combine(root, "upgrade-cache-local"), null, "");
        Directory.CreateDirectory(locations.ClaudeHome);
        File.WriteAllText(Path.Combine(locations.ClaudeHome, ".credentials.json"), JsonSerializer.Serialize(new { claudeAiOauth = new { accessToken = "token-a", subscriptionType = "max" } }));
        File.WriteAllText(Path.Combine(locations.ClaudeHome, ".claude.json"), JsonSerializer.Serialize(new { oauthAccount = new { accountUuid = "account-a", organizationUuid = "org-personal" } }));
        var cache = Path.Combine(root, "upgrade-cache-file", ClaudeQuotaCache.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, EarlierFile("account-a"));
        var settings = new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Claude }] };
        var clock = Start.AddMinutes(10);
        using var handler = new Interface();
        using var http = new HttpClient(handler);
        using var service = new UsageService(new ClaudeFixtureSources(), locations, http, () => clock, quotaCache: cache);
        var snapshots = await service.RefreshAsync(settings);
        var claude = snapshots.Single();
        var entry = settings.EnabledApps.Single();
        check("Claude upgrade cache: 429 right after upgrade still renders legacy reading and collapsed ring",
            handler.Requests > 0 && claude.Quotas.Count == 2 && claude.Quotas.Any(q => q.Minutes == 300 && q.UsedPercent == 34) && claude.IsStale
            && DashboardUsage.Quota(entry, snapshots).Metrics.Count > 0);
        handler.Answers = true;
        clock = clock.AddHours(1);
        var online = (await service.RefreshAsync(settings)).Single();
        var file = File.ReadAllText(cache);
        check("Claude upgrade cache: next online answer migrates cache under org and removes legacy entry",
            online.LiveQuota && !online.IsStale && online.Quotas.Any(q => q.Minutes == 300 && q.UsedPercent == 40)
            && ClaudeQuotaCache.Parse(file, clock, "account-a", "org-personal") is { Quotas.Count: 2 }
            && ClaudeQuotaCache.Parse(file, clock, "account-a", "org-team", earlierReading: true) is null);
    }
}
