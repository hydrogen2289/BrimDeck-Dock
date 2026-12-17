using BrimDeck.Core;

// Last-seen usage persistence: privacy, filtering, independent quota/stats expiry, group truncation, corruption/atomic safety, overlay, and alert suppression.
static class UsageLastSeenTests
{
    const string SecretKey = "SENTINEL-RECORD-KEY-8812", SecretMail = "SENTINEL-someone@example.com", SecretSource = "SENTINEL-SOURCE-TEXT", SecretNote = "SENTINEL-NOTE-TEXT",
        SecretToken = "SENTINEL-sk-ant-oat01-secret", SecretPath = @"SENTINEL-C:\Users\someone\projects", SecretValue = "SENTINEL-SCRIPT-VALUE";

    static DeckSettings Enabled(params ProviderId[] ids)
    {
        var settings = new DeckSettings { Apps = ids.Select(id => new AppEntry { QuotaSource = id, UsageSource = id }).ToList() };
        settings.Normalize();
        return settings;
    }

    static ProviderSnapshot Read(ProviderId id, DateTimeOffset now, double percent = 40, string model = "test-model", long input = 100) => new(id)
    {
        LiveQuota = true, Plan = "Max 5x", Source = SecretSource, Scope = SecretPath, PlanSource = SecretNote, UsageNote = SecretNote,
        Status = SecretToken, StatusLabel = SecretMail, UsageAvailable = true, UsageStart = now.LocalDateTime.Date.AddDays(-29),
        Details = new() { ["account"] = SecretMail, ["token"] = SecretToken },
        Metrics =
        [
            new UsageMetric(MetricKind.Percent, "5 小时") { Id = "five", Window = 300, Percent = percent, ResetAt = now.AddHours(2), Note = SecretNote },
            new UsageMetric(MetricKind.Text, "script title") { Id = "0", Percent = 10, Value = SecretValue, Note = SecretNote }
        ],
        Entries =
        [
            new(SecretKey + "1", now.AddHours(-2), model, input, 10, 5, 0, 20, .5m),
            new(SecretKey + "2", now.AddHours(-3), model, 50, 0, 0, 0, 5, .25m),
            new(SecretKey + "3", now.AddDays(-2), "other-model", 7, 0, 0, 0, 3),
        ]
    };

    public static void Run(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "usage-last-seen"); Directory.CreateDirectory(folder);
        var now = new DateTimeOffset(DateTime.Today.AddHours(15));
        string File(string name) => Path.Combine(folder, name);
        var settings = Enabled(ProviderId.Claude, ProviderId.Codex);

        // Round-trip privacy, stale flags, and daily model aggregation.
        {
            var path = File("round-trip.json");
            new UsageLastSeen(path, () => now).Save([Read(ProviderId.Claude, now)], settings);
            var text = System.IO.File.ReadAllText(path);
            var claude = new UsageLastSeen(path, () => now).Load(settings).Single();
            check("UsageLastSeen strips secrets/free-form text and restores stale quotas and daily model totals",
                new[] { SecretKey, SecretMail, SecretSource, SecretNote, SecretToken, SecretPath, SecretValue, "script title" }.All(s => !text.Contains(s))
                && claude is { Id: ProviderId.Claude, Plan: "Max 5x", IsStale: true, LiveQuota: false, UsageAvailable: true }
                && claude.Metrics.Single() is { Id: "five", Window: 300, Percent: 40, ResetAt: not null }
                && claude.QuotaTime == now && claude.LastSeenAt == now
                && claude.Entries.Count == 2 && claude.Entries.Where(e => e.Model == "test-model").Sum(e => e.Total) == 190
                && claude.Entries.Where(e => e.Model == "test-model").Sum(e => e.ReportedCostUsd ?? 0) == .75m
                && claude.Entries.All(e => e.Key == "last-seen" && e.Time.LocalDateTime == e.Time.LocalDateTime.Date));
        }

        // Filtering: custom, disabled, restored, and unwanted usage.
        {
            var path = File("filter.json");
            var custom = Read(ProviderId.Custom, now); custom.Configurations = ["ABCDEF"];
            var restored = Read(ProviderId.Codex, now); restored.LastSeenAt = now;
            new UsageLastSeen(path, () => now).Save([custom, Read(ProviderId.Claude, now), restored, Read(ProviderId.Codex, now, 10)], Enabled(ProviderId.Claude, ProviderId.Custom));
            var hidden = Enabled(ProviderId.Claude); hidden.UsagePage = false; hidden.Style = CompactStyle.Notch; hidden.NotchSummary = false;
            check("Custom, disabled, restored, and unwanted providers are excluded on save and load",
                new UsageLastSeen(path, () => now).Load(Enabled(ProviderId.Claude, ProviderId.Codex, ProviderId.Custom)).Select(s => s.Id).SequenceEqual([ProviderId.Claude])
                && new UsageLastSeen(path, () => now).Load(Enabled(ProviderId.Codex)).Count == 0
                && new UsageLastSeen(path, () => now).Load(hidden).Count == 0);
        }

        // Age caps, future clock rejection, independent quota/totals aging (#275), and reset window dropping.
        {
            var path = File("age.json");
            var quotaOnlyCodex = Read(ProviderId.Codex, now); quotaOnlyCodex.UsageAvailable = false; quotaOnlyCodex.Entries = [];
            new UsageLastSeen(path, () => now).Save([Read(ProviderId.Claude, now), quotaOnlyCodex], settings);
            var afterReset = new UsageLastSeen(path, () => now.AddHours(3)).Load(settings);
            var kept = Read(ProviderId.Claude, now); kept.IsStale = true; kept.QuotaTime = now.AddHours(-30);
            var oldPath = File("age-kept.json"); new UsageLastSeen(oldPath, () => now).Save([kept], settings);
            var partsPath = File("age-parts.json"); var clock = now; var store = new UsageLastSeen(partsPath, () => clock);
            store.Save([Read(ProviderId.Claude, now)], settings);
            clock = now.AddHours(23);
            var quotaOnly = Read(ProviderId.Claude, clock, 60); quotaOnly.UsageAvailable = false; quotaOnly.Entries = [];
            store.Save([quotaOnly], settings);
            var shown = new UsageLastSeen(partsPath, () => now.AddHours(24.5)).Load(settings);
            check("Age/future/reset caps expire quotas and totals independently and drop empty providers",
                new UsageLastSeen(path, () => now.AddHours(23)).Load(settings).Count == 1
                && new UsageLastSeen(path, () => now.AddHours(25)).Load(settings).Count == 0
                && new UsageLastSeen(path, () => now.AddHours(-2)).Load(settings).Count == 0
                && afterReset is [{ Id: ProviderId.Claude, Metrics.Count: 0, Entries.Count: > 0 }]
                && new UsageLastSeen(oldPath, () => now).Load(settings) is [{ Metrics.Count: 0, UsageAvailable: true }]
                && shown is [{ Metrics.Count: 1, UsageAvailable: false, Entries.Count: 0 }] && shown[0].Metrics[0].Percent == 60
                && new UsageLastSeen(partsPath, () => now.AddHours(47.5)).Load(settings).Count == 0);
        }

        // Whole-day truncation up to group limit and single-day overflow.
        {
            var path = File("groups.json");
            var many = Read(ProviderId.Claude, now);
            many.Entries = [.. Enumerable.Range(0, 10).SelectMany(day => Enumerable.Range(0, 50).Select(model => new TokenEntry("k", now.AddDays(-day), "m" + model, 10, 0, 0, 0, 1)))];
            many.UsageStart = now.LocalDateTime.Date.AddDays(-29);
            new UsageLastSeen(path, () => now).Save([many], settings);
            var shown = new UsageLastSeen(path, () => now).Load(settings).Single();
            var start = now.LocalDateTime.Date.AddDays(-7);
            var month = ModelUsage.Filter([shown], new HashSet<ProviderId> { ProviderId.Claude }, UsageDateRange.Recent(30, now.LocalDateTime.Date));
            var week = ModelUsage.Filter([shown], new HashSet<ProviderId> { ProviderId.Claude }, UsageDateRange.Recent(7, now.LocalDateTime.Date));
            var crowded = Read(ProviderId.Claude, now);
            crowded.Entries = [.. Enumerable.Range(0, 450).Select(model => new TokenEntry("k", now, "m" + model, 10, 0, 0, 0, 1))];
            var crowdedPath = File("groups-day.json"); new UsageLastSeen(crowdedPath, () => now).Save([crowded], settings);
            check("Totals truncate by whole days with updated UsageStart, and a single day over limit drops totals but keeps quota",
                shown.UsageAvailable && shown.Entries.Count == 400 && shown.UsageStart == start
                && month.IncompleteProviders.Contains(ProviderId.Claude) && !week.IncompleteProviders.Contains(ProviderId.Claude)
                && new UsageLastSeen(crowdedPath, () => now).Load(settings) is [{ UsageAvailable: false, Entries.Count: 0, Metrics.Count: 1 }]);
        }

        // Corrupt, wrong-version, unknown-provider, oversize, partial-null, missing files, and atomic write safety.
        {
            var good = File("good.json"); new UsageLastSeen(good, () => now).Save([Read(ProviderId.Claude, now)], settings);
            var text = System.IO.File.ReadAllText(good);
            List<ProviderSnapshot> LoadText(string name, string content) { var p = File(name); System.IO.File.WriteAllText(p, content); return new UsageLastSeen(p, () => now).Load(settings); }
            var atomicPath = File("atomic.json"); var store = new UsageLastSeen(atomicPath, () => now);
            store.Save([Read(ProviderId.Claude, now, 40)], settings);
            var before = System.IO.File.ReadAllText(atomicPath);
            Directory.CreateDirectory(atomicPath + ".tmp");
            bool failedWrite = !store.Save([Read(ProviderId.Claude, now, 90)], settings) && System.IO.File.ReadAllText(atomicPath) == before;
            Directory.Delete(atomicPath + ".tmp");
            bool recoveredWrite = store.Save([Read(ProviderId.Claude, now, 90)], settings) && new UsageLastSeen(atomicPath, () => now).Load(settings).Single().Metrics[0].Percent == 90;
            check("Corrupt/incompatible/oversize/missing files fail safely, partial nulls keep valid rows, and writes are atomic",
                LoadText("corrupt.json", text[..(text.Length / 2)]).Count == 0
                && LoadText("version.json", text.Replace("\"Version\":1", "\"Version\":2")).Count == 0
                && LoadText("unknown.json", text.Replace("\"Claude\"", "\"NoSuchSource\"")).Count == 0
                && LoadText("big.json", text + new string(' ', UsageLastSeen.MaxFileBytes)).Count == 0
                && LoadText("holes.json", text.Replace("\"Providers\":[", "\"Providers\":[null,")).Count == 1
                && new UsageLastSeen(File("missing.json"), () => now).Load(settings).Count == 0
                && failedWrite && recoveredWrite);
        }

        // Write throttling, partial failure preservation, restart/clock-step-back/NaN handling, Clear(), and file size cap.
        {
            var path = File("throttle.json"); var clock = now; var store = new UsageLastSeen(path, () => clock);
            store.Save([Read(ProviderId.Claude, now, 40)], settings);
            clock = now.AddMinutes(1);
            bool skippedSame = !store.Save([Read(ProviderId.Claude, now, 40)], settings);
            bool wroteChanged = store.Save([Read(ProviderId.Claude, now, 41)], settings);
            clock = now.AddMinutes(13);
            bool refreshedTime = store.Save([Read(ProviderId.Claude, now, 41)], settings) && new UsageLastSeen(path, () => clock).Load(settings).Single().LastSeenAt == clock;
            clock = now.AddHours(1);
            var logsOnly = new ProviderSnapshot(ProviderId.Claude) { UsageAvailable = true, Entries = [new("k", clock, "newer-model", 1000, 0, 0, 0, 1)], StatusLabel = "读取超时" };
            store.Save([logsOnly, Read(ProviderId.Codex, clock)], settings);
            var merged = new UsageLastSeen(path, () => clock).Load(settings).Single(s => s.Id == ProviderId.Claude);
            var restarted = new UsageLastSeen(path, () => now.AddHours(2)); restarted.Load(settings);
            bool firstRestartWrites = restarted.Save([Read(ProviderId.Claude, now, 41)], settings);
            var backClock = now.AddMinutes(-30);
            bool clockBackWrites = new UsageLastSeen(path, () => backClock).Save([Read(ProviderId.Claude, now, 41)], settings);
            var broken = Read(ProviderId.Claude, now, 40);
            broken.Metrics = [.. broken.Metrics, new UsageMetric(MetricKind.Percent, "broken") { Id = "x", Percent = double.NaN }, new UsageMetric(MetricKind.Percent, "inf") { Id = "y", Percent = double.PositiveInfinity }];
            var nanPath = File("nan.json");
            bool nanFiltered = new UsageLastSeen(nanPath, () => now).Save([broken], settings)
                && new UsageLastSeen(nanPath, () => now).Load(settings).Single().Metrics.Select(m => m.Id).SequenceEqual(["five"]);
            store.Clear();
            check("Write throttling, partial-part retention, restart/clock-back writes, NaN filtering, and Clear work cleanly",
                skippedSame && wroteChanged && refreshedTime
                && merged.Metrics[0].Percent == 41 && merged.QuotaTime == now.AddMinutes(13) && merged.Entries.Any(e => e.Model == "newer-model")
                && firstRestartWrites && clockBackWrites && nanFiltered && !System.IO.File.Exists(path));

            ProviderId[] many = [ProviderId.Claude, ProviderId.Codex, ProviderId.Cursor, ProviderId.Antigravity, ProviderId.Kimi, ProviderId.OpenCode, ProviderId.ZCode, ProviderId.Dsh, ProviderId.CodeAgent, ProviderId.WorkBuddy, ProviderId.MiMo];
            var all = Enabled(many); var sizePath = File("size.json");
            var round = many.Select(id => { var s = Read(id, now); s.Entries = [.. Enumerable.Range(0, 2000).Select(i => new TokenEntry("k", now.AddDays(-(i % 30)), "model-with-a-long-name-" + new string('x', 60) + id + "-" + i, 1000 + i, 1, 1, 0, 1))]; return s; }).ToList();
            bool written = new UsageLastSeen(sizePath, () => now).Save(round, all);
            var loaded = new UsageLastSeen(sizePath, () => now).Load(all);
            check("Oversize rounds trim token totals first to stay within MaxFileBytes while keeping quotas",
                written && new FileInfo(sizePath).Length <= UsageLastSeen.MaxFileBytes && loaded.Count == all.RequiredProviders.Count
                && loaded.All(s => !s.UsageAvailable && s.Entries.Count == 0 && s.Metrics.Count == 1));
        }

        // Overlay, Display, and QuotaLevels alert suppression.
        {
            var path = File("overlay.json");
            new UsageLastSeen(path, () => now).Save([Read(ProviderId.Claude, now, 10), Read(ProviderId.Codex, now, 40)], settings);
            var restored = new UsageLastSeen(path, () => now).Load(settings);
            var codex = Read(ProviderId.Codex, now.AddMinutes(1), 12); codex.Quotas = [];
            var partial = UsageLastSeen.Overlay([codex], restored);
            var failed = new ProviderSnapshot(ProviderId.Claude) { StatusLabel = "读取失败", Status = "x" };
            var columns = DashboardUsage.Columns(settings, partial);
            check("Overlay/Display replace restored snapshots provider-by-provider on live or failed reads and separate Claude local-quota",
                UsageLastSeen.Display([codex], restored, false).Count == 2 && UsageLastSeen.Display([codex], restored, true).Single() == codex
                && partial.Single(s => s.Id == ProviderId.Codex) is { LastSeenAt: null, IsStale: false }
                && partial.Single(s => s.Id == ProviderId.Claude).LastSeenAt is not null
                && UsageLastSeen.Overlay([failed, codex], restored).Single(s => s.Id == ProviderId.Claude).LastSeenAt is null
                && columns.Single(c => c.Entry.QuotaSource == ProviderId.Claude).Quota.LastSeenAt is not null
                && UsageLastSeen.Overlay([new ProviderSnapshot(ProviderId.Claude) { Configurations = [ProviderCatalog.LocalQuota] }], restored).Count == 3);

            var levels = new QuotaLevels();
            var kept = Read(ProviderId.Claude, now, 99); kept.IsStale = true;
            var fresh = new QuotaLevels();
            check("Restored and stale readings never seed or raise quota level notices; genuine fresh rises still alert",
                levels.Update(settings, restored) is null
                && levels.Update(settings, [Read(ProviderId.Claude, now.AddSeconds(5), 97)]) is null
                && levels.Update(settings, [Read(ProviderId.Claude, now.AddSeconds(65), 20)]) is null
                && levels.Update(settings, [Read(ProviderId.Claude, now.AddSeconds(125), 96)]) is { Used: 96, Metric.Id: "five" }
                && fresh.Update(settings, [Read(ProviderId.Claude, now, 10)]) is null
                && fresh.Update(settings, restored) is null
                && fresh.Update(settings, [kept]) is null);
        }
    }
}
