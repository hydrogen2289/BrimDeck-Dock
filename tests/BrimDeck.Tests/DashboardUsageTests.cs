using System.Net;
using System.Text.Json;
using BrimDeck.Core;

internal static class DashboardUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        // Legacy numeric source IDs and Id -> QuotaSource/UsageSource migration.
        (int Stored, ProviderId Source, string Key)[] savedSources =
        [
            (17, ProviderId.OpenCode, "opencode"), (18, ProviderId.OpenCodeGo, "opencode-go"),
            (22, ProviderId.CommandCode, "commandcode"), (23, ProviderId.CommandCodeApi, "commandcode-api"),
            (26, ProviderId.MiMo, "mimo"), (31, ProviderId.Qoder, "qoder"), (32, ProviderId.QoderCn, "qoder-cn"),
            (33, ProviderId.Qianwen, "qianwen"), (34, ProviderId.QwenCloud, "qwencloud"),
            (35, ProviderId.QwenWorkCn, "qwenwork-cn"), (36, ProviderId.QwenWork, "qwenwork")
        ];
        bool allSavedMatch = savedSources.All(s => JsonSerializer.Deserialize<AppEntry>($$"""{"QuotaSource":{{s.Stored}}}""")!.QuotaSource == s.Source && ProviderCatalog.Key(s.Source) == s.Key);
        var legacy = SettingsMigrations.Read("""{"Apps":[{"Id":1,"Enabled":true,"ThemeColor":"#123456"},{"Id":0,"Enabled":false}]}""");
        legacy.Normalize();
        var oldIdentity = legacy.Apps[0].InstanceId;
        var serialized = JsonSerializer.Serialize(legacy);
        var migrated = JsonSerializer.Deserialize<DeckSettings>(serialized)!; migrated.Normalize();
        check("Saved numeric source IDs and legacy AppEntry.Id settings migrate stably without emitting Id",
            allSavedMatch && legacy.Apps[0] is { QuotaSource: ProviderId.Codex, UsageSource: ProviderId.Codex, Name: "Codex", Theme: "#123456" }
            && migrated.Apps[0].InstanceId == oldIdentity
            && !JsonDocument.Parse(serialized).RootElement.GetProperty("Apps").EnumerateArray().Any(app => app.TryGetProperty("Id", out _)));

        // Mixed/duplicate columns, display names, RequiredProviders/StatisticsProviders, Copy ID repair, and visibility gating.
        var mixed = new AppEntry { QuotaSource = ProviderId.Claude, UsageSource = ProviderId.Codex };
        var duplicate = mixed.Copy(); duplicate.InstanceId = Guid.NewGuid(); duplicate.DisplayName = "工作用量"; duplicate.ThemeColor = "#FF0000";
        var settings = new DeckSettings { Apps = [mixed, duplicate] }; settings.Normalize();
        mixed.QuotaSource = ProviderId.Antigravity; duplicate.QuotaSource = ProviderId.Antigravity;
        bool namesHandled = mixed.Name == "Antigravity" && duplicate.Name == "工作用量" && duplicate.Theme == "#FF0000";
        mixed.QuotaSource = duplicate.QuotaSource = ProviderId.Claude;
        mixed.Enabled = false; bool stillEnabled = settings.Enabled(ProviderId.Claude) && settings.Enabled(ProviderId.Codex); mixed.Enabled = true;
        var now = DateTimeOffset.Now;
        var quota = new ProviderSnapshot(ProviderId.Claude) { Plan = "Quota plan", LiveQuota = true, Quotas = [new("每周", 71, now.AddDays(1))], UsageAvailable = true, Entries = [new("wrong", now, "wrong", 9999, 0, 0, 0, 0)] };
        var usage = new ProviderSnapshot(ProviderId.Codex) { UsageAvailable = true, Entries = [new("stats", now, "test-model", 80, 5, 0, 0, 15, .25m)] };
        var columns = DashboardUsage.Columns(settings, [quota, usage]);
        var missingQuota = DashboardUsage.Columns(settings, [usage])[0];
        var missingUsage = DashboardUsage.Columns(settings, [quota])[0];
        var total = ModelUsage.Filter(DashboardUsage.Statistics(settings, [quota, usage]), settings.StatisticsProviders.ToHashSet(), UsageDateRange.Recent(1, DateTime.Today));
        settings.UsagePage = false; bool ringsKeep = settings.RequiredProviders.Count > 0;
        settings.NotchSummary = false; bool noneWanted = settings.RequiredProviders.Count == 0 && DashboardUsage.Columns(settings, [quota, usage]).Count == 0;
        settings.UsagePage = true; settings.NotchSummary = true;
        var copied = settings.Copy(); copied.Apps.RemoveAt(0); copied.Apps.Add(copied.Apps[0].Copy()); copied.Normalize();
        check("Mixed/duplicate columns isolate quota vs statistics, deduplicate totals, repair copied IDs, and honor visibility switches",
            namesHandled && stillEnabled && settings.RequiredProviders.SetEquals([ProviderId.Claude, ProviderId.Codex])
            && columns.Count == 2 && ReferenceEquals(columns[0].Quota, quota) && ReferenceEquals(columns[0].Usage, usage)
            && missingQuota.Quota.Quotas.Count == 0 && missingQuota.Usage.UsageAvailable
            && !missingUsage.Usage.UsageAvailable && missingUsage.Usage.Entries.Count == 0
            && total.Rows.Count == 1 && total.Entries.Sum(e => e.Total) == 100
            && ringsKeep && noneWanted && copied.Apps.Select(a => a.InstanceId).Distinct().Count() == 2);

        // BalanceTarget & QuotaTargets semantics and normalization.
        var balanceRow = new AppEntry { QuotaSource = ProviderId.DeepSeek, BalanceTarget = 100 };
        var balanceSnapshot = new ProviderSnapshot(ProviderId.DeepSeek) { LiveQuota = true, Configurations = [balanceRow.ConfigurationKey], Metrics =
            [new(MetricKind.Balance, "账户余额") { Id = "total:CNY", Amount = 20, Currency = "CNY" }, new(MetricKind.Balance, "赠送余额") { Id = "granted:CNY", Amount = 5, Currency = "CNY" }] };
        var targeted = DashboardUsage.Quota(balanceRow, [balanceSnapshot]);
        var gifted = new AppEntry { QuotaSource = ProviderId.DeepSeek, BalanceTarget = 100, QuotaTargets = new() { ["granted:CNY"] = 100m, ["total:CNY"] = 7m } };
        var withGift = DashboardUsage.Quota(gifted, [balanceSnapshot]);
        var limited = new ProviderSnapshot(ProviderId.OpenRouter) { Configurations = [new AppEntry { QuotaSource = ProviderId.OpenRouter }.ConfigurationKey], Metrics = [new(MetricKind.Balance, "密钥余额") { Amount = 3, Total = 10, Currency = "USD" }] };
        var normalized = new[] { 0m, -5m, 0.001m, 12.345m, 2_000_000_000m }.Select(v => { var r = new AppEntry { QuotaSource = ProviderId.DeepSeek, BalanceTarget = v }; r.Normalize(); return r.BalanceTarget; }).ToList();
        check("BalanceTarget and QuotaTargets compute shares without mutating shared snapshots, preserve native totals, and normalize amounts",
            targeted.Metrics[0] is { Total: 100, TotalIsTarget: true, UsedPercent: 80 } && targeted.Metrics[1].UsedPercent is null && balanceSnapshot.Metrics[0].Total is null
            && withGift.Metrics[0].UsedPercent == 80 && withGift.Metrics[1] is { Total: 100, UsedPercent: 95 }
            && new UsageMetric(MetricKind.Spend, "今日扣费") { Amount = 3, Total = 10, TotalIsTarget = true }.UsedPercent == 30
            && DashboardUsage.Quota(new AppEntry { QuotaSource = ProviderId.OpenRouter, BalanceTarget = 100 }, [limited]).Metrics[0] is { Total: 10, TotalIsTarget: false }
            && normalized.SequenceEqual([null, null, null, 12.35m, null]));

        // Max 7 enabled apps cap.
        var oversized = new DeckSettings { Apps = Enumerable.Range(1, 9).Select(i => new AppEntry { QuotaSource = ProviderId.Claude, UsageSource = ProviderId.Claude, DisplayName = "应用 " + i, Enabled = i != 1 }).ToList() };
        oversized.Normalize();
        bool capped = oversized.Apps.Count == 9 && oversized.EnabledApps.Count == 7 && !oversized.Apps[8].Enabled && oversized.ShownAppsFull;
        oversized.Apps[3].Enabled = false; oversized.Normalize();
        oversized.SetEnabled(ProviderId.Cursor, true); oversized.Normalize();
        oversized.SetEnabled(ProviderId.Antigravity, true);
        check("Any number of apps can be configured while at most seven are enabled simultaneously",
            capped && oversized.Apps[^2] is { QuotaSource: ProviderId.Cursor, Enabled: true }
            && oversized.Apps[^1] is { QuotaSource: ProviderId.Antigravity, Enabled: false } && oversized.EnabledApps.Count == 7);

        // Source request deduplication and Codex Enterprise personal budget.
        var directory = Path.Combine(root, "source-requests");
        var locations = DataLocations.Resolve(Path.Combine(directory, "home"), Path.Combine(directory, "roaming"), Path.Combine(directory, "local"), null, null);
        Directory.CreateDirectory(locations.CodexHome);
        File.WriteAllText(Path.Combine(locations.CodexHome, "auth.json"), """{"tokens":{"access_token":"fixture-codex"}}""");
        using var handler = new SourceHandler(); using var client = new HttpClient(handler);
        using var service = new UsageService(new SourceDesktop(), locations, client);
        var snapshots = await service.RefreshAsync(settings);
        check("Mixed duplicate columns fetch each underlying source once",
            snapshots.Count == 2 && handler.Requests.Count == 2 && handler.Requests.Distinct().Count() == 2 && snapshots.All(s => s.LiveQuota));

        using (var enterpriseHandler = new SourceHandler
        {
            CodexResponse = """{"plan_type":"ent26","rate_limit":null,"spend_control":{"individual_limit":{"unit":"usd","limit":"100","used":"87.25","remaining":"12.75","remaining_percent":13,"reset_at":1796083200}}}"""
        })
        using (var enterpriseClient = new HttpClient(enterpriseHandler))
        using (var enterpriseService = new UsageService(new SourceDesktop(), locations, enterpriseClient))
        {
            var enterpriseSettings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Codex, UsageSource = ProviderId.Codex }] };
            var enterprise = (await enterpriseService.RefreshAsync(enterpriseSettings)).Single();
            var card = DashboardUsage.Columns(enterpriseSettings, [enterprise]).Single();
            check("Codex Enterprise displays personal spend_control budget when timed windows are absent",
                enterprise.LiveQuota && enterprise.Plan == "ent26" && card.Quota.Metrics.SingleOrDefault() is
                { Kind: MetricKind.Balance, Currency: "USD", Amount: 12.75m, Total: 100m, UsedPercent: 87.25 } b && b.ResetAt == DateTimeOffset.FromUnixTimeSeconds(1796083200));
        }

        // WSL statistics merge, concurrency overlap with network requests, and stuck WSL skip.
        string Line(string id, int input) => JsonSerializer.Serialize(new { timestamp = DateTimeOffset.Now.AddMinutes(-3), type = "assistant", message = new { id, model = "claude-sonnet-4-6", usage = new { input_tokens = input, output_tokens = 0 } } });
        Directory.CreateDirectory(Path.Combine(locations.ClaudeHome, "projects"));
        File.WriteAllLines(Path.Combine(locations.ClaudeHome, "projects", "local.jsonl"), [Line("local-message", 100)]);
        var wslClaude = Path.Combine(directory, "wsl", ".claude"); Directory.CreateDirectory(Path.Combine(wslClaude, "projects"));
        File.WriteAllLines(Path.Combine(wslClaude, "projects", "wsl.jsonl"), [Line("wsl-message", 20), Line("local-message", 100)]);
        var wslSettings = settings.Copy(); wslSettings.IncludeWsl = true;
        var timeline = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan wslStart = default, wslEnd = default;
        using var wslBegun = new ManualResetEventSlim();
        handler.Timeline = timeline; handler.HoldUntil = wslBegun;
        using (var overlapping = new UsageService(new SourceDesktop(), locations, client, null, null,
            () => { handler.Begun.Wait(TimeSpan.FromSeconds(5)); wslStart = timeline.Elapsed; wslBegun.Set(); Thread.Sleep(50); wslEnd = timeline.Elapsed; return [new WslHome("Test", wslClaude, "")]; },
            TimeSpan.FromSeconds(15)))
        {
            var withWsl = (await overlapping.RefreshAsync(wslSettings)).Single(s => s.Id == ProviderId.Claude);
            handler.Timeline = null; handler.HoldUntil = null;
            var withoutWsl = (await overlapping.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Claude);
            check("WSL statistics merge without double-counting, overlap network I/O, and stay excluded when disabled",
                handler.Busy is { } busy && wslStart < busy.End && busy.Start < wslEnd
                && withWsl.Entries.Sum(e => e.Total) == 120 && withoutWsl.Entries.Sum(e => e.Total) == 100);
        }
        using var release = new ManualResetEventSlim();
        using (var stuck = new UsageService(new SourceDesktop(), locations, client, null, null, () => { release.Wait(TimeSpan.FromSeconds(20)); return [new WslHome("Test", wslClaude, "")]; }, TimeSpan.FromMilliseconds(1000)))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var all = await stuck.RefreshAsync(wslSettings);
            var claude = all.Single(s => s.Id == ProviderId.Claude);
            bool skippedFirst = clock.Elapsed < TimeSpan.FromSeconds(5) && claude.Entries.Sum(e => e.Total) == 100 && !claude.UsageComplete && all.Single(s => s.Id == ProviderId.Codex).LiveQuota;
            clock.Restart();
            var again = (await stuck.RefreshAsync(wslSettings)).Single(s => s.Id == ProviderId.Claude);
            release.Set();
            check("Stuck WSL read is skipped without blocking other providers or re-waiting every round",
                skippedFirst && clock.Elapsed < TimeSpan.FromMilliseconds(700) && again.Entries.Sum(e => e.Total) == 100);
        }
    }

    private sealed class SourceDesktop : IDesktopSources
    {
        public ClaudeDesktopState ReadClaudeDesktop(DataLocations locations) => new(true, [new("fixture-claude", "pro", ClaudeSignIn.Desktop)]);
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unselected Cursor source was read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unselected Antigravity source was read");
    }

    private sealed class SourceHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string CodexResponse { get; init; } = """{"rate_limit":{"primary_window":{"used_percent":22,"limit_window_seconds":18000}}}""";
        public System.Diagnostics.Stopwatch? Timeline { get; set; }
        public (TimeSpan Start, TimeSpan End)? Busy { get; private set; }
        public ManualResetEventSlim Begun { get; } = new();
        public ManualResetEventSlim? HoldUntil { get; set; }
        private readonly object _gate = new();
        protected override void Dispose(bool disposing) { if (disposing) Begun.Dispose(); base.Dispose(disposing); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var timeline = Timeline; var start = timeline?.Elapsed;
            if (timeline is not null) { Begun.Set(); if (HoldUntil is { } hold) await Task.Run(() => hold.Wait(TimeSpan.FromSeconds(5)), cancellationToken); }
            if (timeline is not null && start is { } began)
                lock (_gate) Busy = Busy is { } busy ? (busy.Start < began ? busy.Start : began, timeline.Elapsed) : (began, timeline.Elapsed);
            var destination = request.RequestUri!.AbsoluteUri;
            if (destination == "https://api.anthropic.com/api/oauth/profile") return new HttpResponseMessage(HttpStatusCode.NotFound);
            Requests.Add(destination);
            var json = destination switch
            {
                "https://api.anthropic.com/api/oauth/usage" => """{"five_hour":{"utilization":71}}""",
                "https://chatgpt.com/backend-api/wham/usage" => CodexResponse,
                _ => throw new InvalidOperationException("Unexpected destination")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
