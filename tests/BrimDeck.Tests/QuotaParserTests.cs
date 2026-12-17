using System.Text.Json;
using BrimDeck.Core;

internal static class QuotaParserTests
{
    public static async Task Run(Action<string, bool> check)
    {
        var now = DateTimeOffset.Now;
        var plusQuotas = QuotaParser.Codex(Json("""
            {"plan_type":"plus","rate_limit":{"primary_window":{"used_percent":42,"limit_window_seconds":18000,"reset_after_seconds":1800},"secondary_window":{"used_percent":16,"limit_window_seconds":604800,"reset_after_seconds":3600}}}
            """), now, true);
        var localQuotas = QuotaParser.Codex(Json("""
            {"primary":{"used_percent":16,"window_minutes":10080},"secondary":{"used_percent":42,"window_minutes":300}}
            """), now, false);
        check("Codex parses relative resets, duration-based windows, weekly-only plans, zero, and empty payloads",
            plusQuotas.Count == 2 && plusQuotas.Single(x => x.Minutes == 300).UsedPercent == 42 && Math.Abs((plusQuotas[0].ResetAt!.Value - now).TotalSeconds - 1800) < .1
            && localQuotas.Single(x => x.Minutes == 300).UsedPercent == 42 && localQuotas.Single(x => x.Minutes == 10080).UsedPercent == 16
            && QuotaParser.Codex(Json("""{"plan_type":"pro","rate_limit":{"primary_window":null,"secondary_window":{"used_percent":26,"limit_window_seconds":604800}}}"""), now, true).Single().Minutes == 10080
            && QuotaParser.Codex(Json("{}"), now, true).Count == 0
            && QuotaParser.Codex(Json("""{"primary":{"used_percent":0,"window_minutes":300}}"""), now, false).Single().Remaining == 100);

        check("Claude parses fractional resets and skips unknown profile tiers",
            QuotaParser.Claude(Json("""{"five_hour":{"utilization":25,"resets_at":"2026-09-06T12:33:44.123456Z"}}""")).Single().ResetAt is not null
            && PlanParser.ClaudeProfile(Json("""{"oauthAccount":{"organizationRateLimitTier":"unknown"}}""")) == "");

        var cursor = QuotaParser.Cursor(Json("""{"individualUsage":{"plan":{"autoPercentUsed":"12.5","apiPercentUsed":20}},"billingCycleEnd":"1789000000000"}"""));
        var unifiedCursor = Json("""{"billingCycleStart":"1793589134270","billingCycleEnd":"1794193934270","planUsage":{"autoPercentUsed":0.2,"apiPercentUsed":0,"totalPercentUsed":0.2}}""");
        check("Cursor parses legacy fractional percents, unified weekly plans, and plan membership",
            cursor.Count == 2 && cursor[0].UsedPercent == 12.5 && cursor[0].ResetAt is not null
            && QuotaParser.Cursor(unifiedCursor, unified: true).Single() is { UsedPercent: 0.2, Minutes: 10080 }
            && QuotaParser.Cursor(Json("""{"planUsage":{"autoPercentUsed":0.2}}"""), unified: true).Count == 0
            && PlanParser.Cursor(Json("""{"membershipType":"free"}""")) == "free"
            && PlanParser.Cursor(Json("""{"planUsage":{"totalPercentUsed":0}}""")) == "");

        check("Grok Bot SandUsage parses percent and reset and skips missing percent",
            QuotaParser.SandUsage(Json("""{"usagePercent":0.856,"nextResetTimestampUtc":"2026-10-18T07:21:38.721Z"}""")) is { UsedPercent: 0.856, ResetAt: not null }
            && QuotaParser.SandUsage(Json("""{"nextResetTimestampUtc":"2026-10-18T07:21:38.721Z"}""")) is null);

        var antigravityQuotas = QuotaParser.Antigravity(Json("""
            {"response":{"groups":[
              {"displayName":"Gemini Models","buckets":[
                {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.75},
                {"bucketId":"gemini-5h","window":"5h","remainingFraction":1},
                {"bucketId":"gemini-4-argon-weekly","window":"weekly","remainingFraction":0.5}]},
              {"displayName":"Claude and GPT models","buckets":[{"bucketId":"3p-weekly","window":"weekly","remainingFraction":1}]},
              {"displayName":"Preview Models","buckets":[
                {"bucketId":"preview-weekly","window":"weekly","remainingFraction":1},
                {"bucketId":"preview-burst","displayName":"Burst Limit","remainingFraction":1},
                {"bucketId":"preview-off","window":"5h","remainingFraction":1,"disabled":true}]}]}}
            """));
        check("Antigravity parses known/Argon/unknown buckets, zero vs missing fractions, and plan tier precedence",
            antigravityQuotas.Select(q => (q.Label, q.Minutes)).SequenceEqual([
                ("Gemini · 每周", (int?)10080), ("Gemini · 5 小时", 300), ("Argon · 每周", 10080),
                ("Claude · 每周", 10080), ("Preview Models · 每周", 10080), ("Preview Models · Burst Limit", null)])
            && antigravityQuotas[2].UsedPercent == 50
            && QuotaParser.Antigravity(Json("""{"groups":[{"buckets":[{"bucketId":"argon-weekly","remainingFraction":1}]}]}""")).Single() is { Label: "Argon · 每周", Minutes: 10080 }
            && QuotaParser.Antigravity(Json("""{"groups":[{"buckets":[{"bucketId":"gemini-5h","remainingFraction":0}]}]}""")).Single().Remaining == 0
            && QuotaParser.Antigravity(Json("""{"userStatus":{"cascadeModelConfigData":{"clientModelConfigs":[{"label":"A","quotaInfo":{}}]}}}""")).Count == 0
            && PlanParser.Antigravity(Json("""{"userStatus":{"userTier":{"name":"Example Tier"},"planStatus":{"planInfo":{"planName":"Pro"}}}}""")) == "Example Tier"
            && PlanParser.Antigravity(Json("""{"groups":[{"buckets":[{"bucketId":"gemini-weekly","remainingFraction":1}]}]}""")) == "");

        var failingDesktop = new FailingDesktopSources();
        using var service = new UsageService(failingDesktop);
        var onlyAntigravity = new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Antigravity }] };
        var failed = (await service.RefreshAsync(onlyAntigravity)).Single();
        failingDesktop.Fail = false;
        var recovered = (await service.RefreshAsync(onlyAntigravity)).Single();
        failingDesktop.Unreadable = true;
        var elevated = (await service.RefreshAsync(onlyAntigravity)).Single();
        check("Antigravity process discovery failure, recovery, and unreadable elevated server are distinct",
            failed.StatusLabel == "检测失败" && !failed.Status.Contains("登录", StringComparison.Ordinal)
            && recovered.StatusLabel != failed.StatusLabel
            && elevated.StatusLabel == "无法读取" && elevated.Status.Contains("管理员", StringComparison.Ordinal));
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
}

sealed class FailingDesktopSources : IDesktopSources
{
    public bool Fail { get; set; } = true;
    public bool Unreadable { get; set; }
    public bool AntigravityUnreadable => Unreadable;
    public string? ReadCursorToken(string database) => null;
    public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation)
        => Fail ? Task.FromException<IReadOnlyList<LocalEndpoint>>(new System.Runtime.InteropServices.COMException()) : Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
}
