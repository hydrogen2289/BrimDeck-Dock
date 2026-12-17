using BrimDeck.Core;

// Collapsed quota rings, count text formatting, and ring letter extraction (absorbs QuotaCountTextTests & RingLetterTests).
internal static class QuotaRingTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        static ProviderSnapshot Snapshot(params Quota[] quotas) => new(ProviderId.Claude) { Quotas = [.. quotas] };
        static QuotaRing Of(params Quota[] quotas) => QuotaRing.For(Snapshot(quotas));
        static bool Is(QuotaRing ring, params double?[] shares) => ring.Shares.SequenceEqual(shares);

        var codex = Of(new("5 小时额度", 35, null, 300), new("每周额度", 88, null, 10080));
        var claude = Of(new("每周额度", 41, null, 10080), new("Sonnet 每周", 55, null, 10080), new("5 小时额度", 72, null, 300));
        var antigravity = Of(new("Gemini · 5 小时", 60, null, 300), new("Gemini · 每周", 20, null, 10080), new("Claude · 5 小时", 12, null, 300), new("Claude · 每周", 8, null, 10080));
        check("Nested ring default ordering: shortest window first, overall week before model weeks, group order, max 3 rings",
            Is(codex, 35, 88) && Is(claude, 72, 41, 55) && Is(antigravity, 60, 20, 12)
            && Is(Of(new("每月", 5, null, 43200), new("每周额度", 15, null, 10080), new("5 小时额度", 25, null, 300), new("每日", 35, null, 1440)), 25, 35, 15));

        var glm = QuotaRing.For(new ProviderSnapshot(ProviderId.GlmChina) { Metrics = [
            new UsageMetric(MetricKind.Percent, "5 小时") { Id = "TOKENS_LIMIT:3:5:0", Percent = 20, Window = 300 },
            new UsageMetric(MetricKind.Percent, "每周") { Id = "TOKENS_LIMIT:6:1:1", Percent = 12, Window = 10080 },
            new UsageMetric(MetricKind.Count, "工具调用") { Id = "tools", Used = 80, Total = 100 }] });
        var balance = QuotaRing.For(new ProviderSnapshot(ProviderId.Claude) { Metrics = [new UsageMetric(MetricKind.Balance, "账户余额") { Amount = 5m, Currency = "USD" }] });
        var nothing = QuotaRing.For(new ProviderSnapshot(ProviderId.Claude) { StatusLabel = "未登录" });
        check("Windowless metrics come after windows, NaN is skipped, bare balance fills ring, empty snapshot is zero",
            Is(glm, 20, 12, 80) && Is(Of(new("Gemini Pro", 64, null), new("5 小时额度", 30, null, 300)), 30, 64)
            && Is(Of(new("5 小时额度", double.NaN, null, 300), new("每周额度", 25, null, 10080)), 25)
            && Is(balance, 100) && Is(nothing, 0));

        var left = QuotaRing.For(Snapshot(new("5 小时额度", 35, null, 300), new("每周额度", 88, null, 10080)), null, QuotaRingStyle.Nested, true);
        check("Remaining mode inverts shares to 100 minus used", Is(left, 65, 12) && left.Detail.Contains("65") && !left.Detail.Contains("88"));

        var fable = Snapshot(new("5 小时额度", 42, null, 300), new("每周额度", 68, null, 10080), new("Fable 每周", 30, null, 10080));
        var three = new AppEntry { RingQuotas = ["5 小时额度", "每周额度", "Fable 每周"] };
        check("Chosen nested rings follow order, keep missing/blank slots, fallback when none reported, and sanitize Slots",
            Is(QuotaRing.For(fable, three, QuotaRingStyle.Nested, false), 42, 68, 30)
            && Is(QuotaRing.For(fable, new AppEntry { RingQuotas = ["5 小时额度", "Opus 每周", "每周额度"] }, QuotaRingStyle.Nested, false), 42, null, 68)
            && Is(QuotaRing.For(fable, new AppEntry { RingQuotas = ["Opus 每周"] }, QuotaRingStyle.Nested, false), 42, 68, 30)
            && Is(QuotaRing.For(fable, new AppEntry { RingQuotas = ["", "", "Fable 每周"] }, QuotaRingStyle.Nested, false), double.NaN, double.NaN, 30)
            && Is(QuotaRing.For(fable, three, QuotaRingStyle.Nested, true), 58, 32, 70)
            && QuotaRing.Slots(["a", "a", "b", "c"]).SequenceEqual(["a", "", "b"]) && QuotaRing.Slots(["", "", ""]).Count == 0);

        check("Single ring shows highest share by default or chosen quota when present, and Automatic/Choices list shares",
            Is(QuotaRing.For(fable, null, QuotaRingStyle.Single, false), 68)
            && Is(QuotaRing.For(fable, new AppEntry { SingleRingQuota = "5 小时额度" }, QuotaRingStyle.Single, true), 58)
            && Is(QuotaRing.For(fable, new AppEntry { SingleRingQuota = "Opus 每周" }, QuotaRingStyle.Single, false), 68)
            && QuotaRing.Automatic(fable).SequenceEqual(["5 小时额度", "每周额度", "Fable 每周"])
            && QuotaRing.Choices(fable).Select(m => m.Id).SequenceEqual(["5 小时额度", "每周额度", "Fable 每周"]));

        static ProviderSnapshot Station() => new(ProviderId.NewApi) { Metrics = [
            new UsageMetric(MetricKind.Balance, "账户余额") { Id = "account", Amount = 20m, Currency = "USD", Total = 100m, TotalIsTarget = true },
            new UsageMetric(MetricKind.Balance, "密钥余额") { Id = "key", Amount = 30m, Total = 50m, Currency = "USD" },
            new UsageMetric(MetricKind.Spend, "今日扣费") { Id = "today", Amount = 3m, Currency = "USD" },
            new UsageMetric(MetricKind.Spend, "密钥累计") { Id = "total", Amount = 12m, Currency = "USD" }] };
        var targeted = new AppEntry { QuotaSource = ProviderId.NewApi, QuotaTargets = new() { ["today"] = 10m, ["key"] = 200m } };
        var subscription = new ProviderSnapshot(ProviderId.Sub2Api) { Metrics = [
            new UsageMetric(MetricKind.Percent, "每日") { Id = "daily", Percent = 10, Window = 1440 },
            new UsageMetric(MetricKind.Balance, "账户余额") { Id = "wallet", Amount = 5m, Currency = "USD" }] };
        check("Relay station balances/spending honor account-balance priority and per-metric QuotaTargets",
            Is(QuotaRing.For(Station()), 80, 40, null)
            && Is(QuotaRing.For(Station(), targeted, QuotaRingStyle.Nested, false), 80, 85, 30)
            && Is(QuotaRing.For(Station(), new AppEntry { SingleRingQuota = "today", QuotaTargets = new() { ["today"] = 6m } }, QuotaRingStyle.Single, false), 50)
            && !QuotaRing.TakesTarget(Station().Metrics[0]) && QuotaRing.TakesTarget(Station().Metrics[1]) && QuotaRing.TakesTarget(Station().Metrics[2])
            && QuotaRing.Automatic(subscription).SequenceEqual(["wallet", "daily"]));

        var store = new SettingsStore(Path.Combine(root, "quota-rings"), "0.1.0");
        var fresh = store.Load();
        bool defaults = fresh.QuotaRingStyle == QuotaRingStyle.Single && !fresh.QuotaRingRemaining && !fresh.QuotaRingLetters;
        fresh.QuotaRingStyle = QuotaRingStyle.Nested; fresh.QuotaRingRemaining = true; fresh.QuotaRingLetters = true;
        fresh.Apps[0].SingleRingQuota = " 每周额度 "; fresh.Apps[0].RingQuotas = ["", "b", "b", "c"]; fresh.Apps[0].QuotaTargets = new() { ["today"] = 12.345m, ["key"] = -1m };
        store.Save(fresh);
        var read = new SettingsStore(store.DirectoryPath, "0.1.0").Load();
        var copy = read.Apps[0].Copy(); copy.RingQuotas.Add("z");
        File.WriteAllText(store.FilePath, """{"AppVersion":"0.1.0","QuotaRingStyle":7}""");
        var odd = new SettingsStore(store.DirectoryPath, "0.1.0").Load();
        check("Quota ring and ring-letter settings default cleanly, sanitize on round-trip, isolate Copy, and handle unknown values",
            defaults && read.QuotaRingStyle == QuotaRingStyle.Nested && read.QuotaRingRemaining && read.QuotaRingLetters
            && read.Apps[0].SingleRingQuota == "每周额度" && read.Apps[0].RingQuotas.SequenceEqual(["", "b"])
            && read.Apps[0].QuotaTargets.Count == 1 && read.Apps[0].QuotaTargets["today"] == 12.35m
            && read.Apps[0].RingQuotas.Count == 2
            && odd.QuotaRingStyle == QuotaRingStyle.Single && !odd.QuotaRingRemaining && !odd.QuotaRingLetters);

        // Count text formatting (merged from QuotaCountTextTests).
        var credits = new UsageMetric(MetricKind.Count, "套餐积分") { Id = "plan", Unit = "积分", Total = 3000, Used = 1200 };
        var overdrawn = new UsageMetric(MetricKind.Count, "套餐积分") { Id = "plan", Unit = "积分", Total = 300, Used = 420 };
        var share = new UsageMetric(MetricKind.Percent, "5 小时") { Id = "five", Percent = 40 };
        check("Count metrics format used/left figures, clamp overdrawn left to zero, and leave percent metrics empty",
            credits.CountText == $"{1200m:N0} / {3000m:N0}" && credits.CountLeft == 1800 && credits.CountFigure(true) == $"{1800m:N0} / {3000m:N0}"
            && overdrawn.CountLeft == 0 && overdrawn.CountFigure(true) == $"{0m:N0} / {300m:N0}"
            && share.CountText.Length == 0 && share.CountFigure(true).Length == 0 && share.CountLeft == 0);

        // Ring letter extraction & centering box (merged from RingLetterTests).
        var entry = new AppEntry { QuotaSource = ProviderId.Claude, DisplayName = "Zeta" };
        check("RingLetterFor respects toggle and tracks DisplayName",
            CompactMusicLayout.RingLetterFor(false, "Claude") == "" && CompactMusicLayout.RingLetterFor(true, entry.Name) == "Z");
        string astralLetter = CompactMusicLayout.RingLetter("\U00020BB7野");
        check("RingLetter extracts ASCII/digit/CJK/supplementary-plane Runes, skips punctuation/lone surrogates, and handles empty",
            CompactMusicLayout.RingLetter("claude") == "C" && CompactMusicLayout.RingLetter("  [dsh]") == "D"
            && CompactMusicLayout.RingLetter("1Password") == "1" && CompactMusicLayout.RingLetter("\u6587\u5fc3") == "\u6587"
            && astralLetter == "\U00020BB7" && char.IsSurrogatePair(astralLetter, 0)
            && CompactMusicLayout.RingLetter("\U00010428x") == "\U00010400"
            && CompactMusicLayout.RingLetter("\ud842x") == "X"
            && CompactMusicLayout.RingLetter("  -_ ") == "" && CompactMusicLayout.RingLetter(null) == "");
        var box = CompactMusicLayout.RingLetterBox(5.3, 5.3, 12, .5, .5, 7);
        check("RingLetterBox centers inside the ring within its max size",
            box.Left * 2 + box.Width == 12 && box.Top * 2 + box.Height == 12 && box.Width <= 7 && box.Height <= 7);

        // Collapsed quota details: primary figure, compact reset countdown, detail text composition, layout width and settings persistence.
        var detailSnap = new ProviderSnapshot(ProviderId.Claude)
        {
            Quotas =
            [
                new("5 小时额度", 35, new DateTimeOffset(2026, 11, 17, 12, 30, 0, TimeSpan.Zero)),
                new("每周额度", 70, new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero))
            ]
        };
        check("Quota ring detail: primary figure follows used/remaining setting and single-ring choice",
            QuotaRing.PrimaryFigure(detailSnap, null, false) == "70%"
            && QuotaRing.PrimaryFigure(detailSnap, null, true) == "30%"
            && QuotaRing.PrimaryFigure(detailSnap, new AppEntry { SingleRingQuota = "5 小时额度" }, false) == "35%"
            && QuotaRing.PrimaryFigure(new ProviderSnapshot(ProviderId.Claude), null, false) == "");
        var now = new DateTimeOffset(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
        check("Quota ring detail: compact reset countdown formats minutes, hours, days and due",
            QuotaRing.CompactReset(null, now) == ""
            && QuotaRing.CompactReset(now.AddMinutes(-1), now) == Loc.T("待重置", "Reset due")
            && QuotaRing.CompactReset(now.AddMinutes(45), now) == "45m"
            && QuotaRing.CompactReset(now.AddHours(2).AddMinutes(30), now) == "2h 30m"
            && QuotaRing.CompactReset(now.AddDays(1).AddHours(3), now) == "1d 3h");
        check("Quota ring detail: compact metric label formats window and group",
            QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "5 小时额度") { Window = 300 }) == "5h"
            && QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "每周额度") { Window = 10080 }) == Loc.T("周", "1w")
            && QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "双周额度") { Window = 20160 }) == Loc.T("2周", "2w")
            && QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "Gemini · 5 小时") { Window = 300 }) == "Gemini 5h"
            && QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "Gemini · 每周") { Window = 10080 }, omitGroup: true) == Loc.T("周", "1w")
            && QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "Pro · 每周额度") { Window = 10080 }) != QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Percent, "Pro · Fable 每周") { Window = 10080 })
            && QuotaRing.CompactMetricLabel(new UsageMetric(MetricKind.Balance, "账户余额")) == Loc.Label("账户余额")
            && QuotaRing.CompactMetricLabel(null) == "");
        check("Quota ring detail: detail text joins only enabled non-empty parts",
            QuotaRing.DetailText("Claude", "5h", "35%", "2h 30m", true, true, true, true) == "Claude 5h 35% 2h 30m"
            && QuotaRing.DetailText("Claude", "5h", "35%", "", true, false, true, true) == "Claude 35%"
            && QuotaRing.DetailText("Claude", "5h", "35%", "2h 30m", false, true, true, false) == "5h 35%"
            && QuotaRing.DetailText("Claude", "5h", "35%", "2h 30m", false, false, false, false) == "");
        check("Quota ring detail: NaturalWidth accepts custom ringsWidth for detail labels",
            CompactMusicLayout.NaturalWidth(1, false, 2, false, 0, 0, ringsWidth: 180) == 180);
        // A wide detail strip beside a short lyric and monitor readings must fit all three at their measured widths.
        foreach (double measured in new[] { 9.5, 127.2, 840.5 })
        {
            double lyric = CompactMusicLayout.MeasuredTextSlot(measured);
            double width = CompactMusicLayout.NaturalWidth(1, false, 2, true, 0, 160, textSlot: lyric, ringsWidth: 500);
            var (quotas, readings) = CompactSpacing.Share([230, 258], 12, [160], 0, width - lyric - 16);
            var row = CompactSpacing.Arrange([new(quotas.Window), new(0), new(readings.Window)], 1, lyric, 18, width, 8, 1, 1, lyric);
            check($"Quota details and a {measured}-DIP lyric fit with one gap on each side",
                lyric == Math.Ceiling(measured) + 1 && width == 500 + 8 + lyric + 8 + 160
                && quotas.Travel == 0 && row.Room.SequenceEqual([500d, lyric, 160d]) && row.Gap == 8 && row.Left[0] == 0);
        }
        check("Quota ring detail settings: default off and persist",
            !fresh.QuotaRingNames && !fresh.QuotaRingLabels && !fresh.QuotaRingFigures && !fresh.QuotaRingResets && !fresh.ShowsQuotaDetails);
        fresh.QuotaRingNames = true; fresh.QuotaRingLabels = true; fresh.QuotaRingFigures = true; fresh.QuotaRingResets = true;
        store.Save(fresh);
        var readDetails = new SettingsStore(store.DirectoryPath, "0.1.0").Load();
        check("Quota ring detail settings: read back enabled flags",
            readDetails.QuotaRingNames && readDetails.QuotaRingLabels && readDetails.QuotaRingFigures && readDetails.QuotaRingResets && readDetails.ShowsQuotaDetails);

        var pickedEntry = new AppEntry { CompactQuotas = ["5 小时额度", "missing-id"] };
        check("Quota ring detail metrics: the chosen quotas, else those the single or nested rings show",
            QuotaRing.DetailMetrics(detailSnap, null, QuotaRingStyle.Single).Select(m => m.Id).SequenceEqual(["每周额度"])
            && QuotaRing.DetailMetrics(detailSnap, new AppEntry { SingleRingQuota = "5 小时额度" }, QuotaRingStyle.Single).Select(m => m.Id).SequenceEqual(["5 小时额度"])
            && QuotaRing.DetailMetrics(detailSnap, pickedEntry, QuotaRingStyle.Single).Select(m => m.Id).SequenceEqual(["5 小时额度"])
            && QuotaRing.DetailMetrics(detailSnap, pickedEntry, QuotaRingStyle.Nested).Select(m => m.Id).SequenceEqual(["5 小时额度"])
            && QuotaRing.DetailMetrics(detailSnap, null, QuotaRingStyle.Nested).Select(m => m.Id).SequenceEqual(["5 小时额度", "每周额度"])
            && QuotaRing.DetailMetrics(detailSnap, new AppEntry { RingQuotas = ["每周额度"] }, QuotaRingStyle.Nested).Select(m => m.Id).SequenceEqual(["每周额度"])
            && QuotaRing.DetailMetrics(detailSnap, new AppEntry { CompactQuotas = ["5 小时额度", "每周额度"] }, QuotaRingStyle.Single).Select(m => m.Id).SequenceEqual(["5 小时额度", "每周额度"]));
        var copiedEntry = pickedEntry.Copy(); copiedEntry.CompactQuotas.Add("每周额度");
        check("Quota ring detail settings: copied app keeps its own CompactQuotas", pickedEntry.CompactQuotas.Count == 2 && copiedEntry.CompactQuotas.Count == 3);
        check("Quota ring detail: the quotas chosen beside the ring leave the ring's own quota alone",
            QuotaRing.PrimaryFigure(detailSnap, new AppEntry { CompactQuotas = ["5 小时额度"] }, false) == "70%"
            && QuotaRing.For(detailSnap, new AppEntry { CompactQuotas = ["5 小时额度"] }, QuotaRingStyle.Single, false).Shares.SequenceEqual([70d])
            && QuotaRing.For(detailSnap, new AppEntry { SingleRingQuota = "每周额度", CompactQuotas = ["5 小时额度"] }, QuotaRingStyle.Single, false).Shares.SequenceEqual([70d]));

        // The account balance stays the single ring's default whatever is chosen beside the ring.
        var accountSnap = new ProviderSnapshot(ProviderId.NewApi)
        {
            Metrics =
            [
                new(MetricKind.Balance, "账户余额") { Id = "账户余额", Amount = 20m, Total = 100m, TotalIsTarget = true },
                new(MetricKind.Percent, "5 小时额度") { Id = "5 小时额度", Percent = 35, Window = 300 }
            ]
        };
        check("Quota ring detail: the account balance stays the single ring's quota with or without quotas chosen beside it",
            QuotaRing.For(accountSnap, new AppEntry { CompactQuotas = ["5 小时额度"] }, QuotaRingStyle.Single, false).Shares.SequenceEqual([80d])
            && QuotaRing.For(accountSnap, new AppEntry { SingleRingQuota = "账户余额", CompactQuotas = ["5 小时额度"] }, QuotaRingStyle.Single, false).Shares.SequenceEqual([80d]));

        // Custom text metrics without percent appear in detail choices/metrics without altering ring choices.
        var textOnlySnap = new ProviderSnapshot(ProviderId.Custom)
        {
            Metrics = [new(MetricKind.Text, "Monthly") { Id = "monthly", Value = "$12.50" }]
        };
        check("Quota ring detail: label-bearing text metrics without percent stay in detail choices while ring choices stay unchanged",
            QuotaRing.Choices(textOnlySnap).Count == 0
            && QuotaRing.DetailChoices(textOnlySnap).Select(m => m.Id).SequenceEqual(["monthly"])
            && QuotaRing.DetailMetrics(textOnlySnap, null, QuotaRingStyle.Single).Select(m => m.Id).SequenceEqual(["monthly"]));

        // The figure beside a ring: an amount for a balance or a spend (even with a target of its own), a text quota's value, a
        // share for everything else.
        var target = new AppEntry { QuotaTargets = new() { ["gift"] = 50m } };
        check("Quota ring detail figure: balances and spends write their amounts, text quotas their values, the rest their shares",
            QuotaRing.MetricFigure(accountSnap.Metrics[0], null, false) == "20.00"
            && QuotaRing.MetricFigure(new UsageMetric(MetricKind.Balance, "赠送余额") { Id = "gift", Amount = 12.5m, Currency = "CNY" }, target, false) == "¥12.50"
            && QuotaRing.MetricFigure(new UsageMetric(MetricKind.Spend, "今日扣费") { Id = "today", Amount = 3.2m, Currency = "USD", AtLeast = true }, null, true) == "≥$3.20"
            && QuotaRing.MetricFigure(new UsageMetric(MetricKind.Balance, "账户余额") { Currency = "USD" }, null, false) == ""
            && QuotaRing.MetricFigure(textOnlySnap.Metrics[0], null, false) == "$12.50"
            && QuotaRing.MetricFigure(accountSnap.Metrics[1], null, true) == "65%");

        // Without rings the words are always written: with none chosen, the name and the figure. The ring's own quota does not
        // decide what is written, as it is not offered.
        var ringless = new DeckSettings { QuotaRingStyle = QuotaRingStyle.None };
        check("Quota rings off: the words always show, the name and the figure when none is chosen",
            !ringless.ShowsQuotaRings && ringless.ShowsQuotaDetails && ringless.WritesQuotaName && ringless.WritesQuotaFigure
            && new DeckSettings { QuotaRingStyle = QuotaRingStyle.None, QuotaRingResets = true } is { WritesQuotaName: false, WritesQuotaFigure: false, ShowsQuotaDetails: true }
            && new DeckSettings() is { ShowsQuotaRings: true, WritesQuotaName: false, WritesQuotaFigure: false }
            && QuotaRing.Diameter(QuotaRingStyle.None) == QuotaRing.Single
            && QuotaRing.DetailMetrics(detailSnap, new AppEntry { SingleRingQuota = "5 小时额度" }, QuotaRingStyle.None).Select(m => m.Id).SequenceEqual(["每周额度"])
            && QuotaRing.DetailMetrics(detailSnap, new AppEntry { CompactQuotas = ["5 小时额度"] }, QuotaRingStyle.None).Select(m => m.Id).SequenceEqual(["5 小时额度"]));
        ringless.QuotaRingNames = true;
        store.Save(ringless);
        var readRingless = new SettingsStore(store.DirectoryPath, "0.1.0").Load();
        check("Quota rings off: read back", readRingless.QuotaRingStyle == QuotaRingStyle.None && readRingless.QuotaRingNames);

        // Non-generic labels and group prefixes localize in English while keeping the raw GroupName matching key.
        string savedLang = Loc.Language;
        try
        {
            Loc.Use(Loc.English);
            var busyMetric = new UsageMetric(MetricKind.Percent, "外部模型 · 忙时每日额度") { Id = "busy", Percent = 40, Window = 1440 };
            check("Quota ring detail: non-generic labels translate original term and group prefix in English",
                QuotaRing.GroupName(busyMetric.Label) == "外部模型"
                && QuotaRing.CompactMetricLabel(busyMetric) == "Outside models Daily busy-hour limit"
                && QuotaRing.CompactMetricLabel(busyMetric, omitGroup: true) == "Daily busy-hour limit");
        }
        finally { Loc.Use(savedLang); }

        // CompactQuotas supports up to 100 metrics (matching parser cap); any one chip beside the rings shows the details.
        var manyEntry = new AppEntry { CompactQuotas = [.. Enumerable.Range(1, 105).Select(i => $"m{i}")] };
        manyEntry.Normalize();
        check("Quota ring detail settings: CompactQuotas keeps up to 100 items and any one item beside the rings shows details",
            manyEntry.CompactQuotas.Count == 100 && manyEntry.CompactQuotas[39] == "m40"
            && new DeckSettings { QuotaRingResets = true }.ShowsQuotaDetails && new DeckSettings { QuotaRingNames = true }.ShowsQuotaDetails
            && !new DeckSettings().ShowsQuotaDetails);

        // Discrete GlideCycle with Step covers middle stops when animations are disabled.
        var discreteMulti = new GlideCycle(200, Discrete: true, Step: 100);
        check("GlideCycle discrete multi-stop: visits start, middle and end stops",
            discreteMulti.DiscreteStops == 3
            && discreteMulti.Shift(0) == 0
            && discreteMulti.Shift(GlideCycle.StartHold + .1) == -100
            && discreteMulti.Shift(GlideCycle.StartHold + GlideCycle.EndHold + .1) == -200);

        var groupedMetrics = new[]
        {
            new UsageMetric(MetricKind.Percent, "Claude · 每周") { Window = 10080 },
            new UsageMetric(MetricKind.Percent, "GPT OSS · 5 小时") { Window = 300 },
            new UsageMetric(MetricKind.Percent, "Gemini · 5 小时") { Window = 300 },
            new UsageMetric(MetricKind.Percent, "Argon · 每周") { Window = 10080 }
        };
        check("Quota group order: defaults to Gemini, Argon, then shortest-window named groups for Antigravity and follows custom priority",
            QuotaRing.OrderGroups(groupedMetrics, m => m.Label, null, ProviderId.Antigravity, m => m.Window).Select(g => QuotaRing.GroupName(g[0].Label)).SequenceEqual(["Gemini", "Argon", "GPT OSS", "Claude"])
            && QuotaRing.OrderGroups(groupedMetrics, m => m.Label, ["Claude", "Argon"], ProviderId.Antigravity, m => m.Window).Select(g => QuotaRing.GroupName(g[0].Label)).SequenceEqual(["Claude", "Argon", "Gemini", "GPT OSS"]));

        // Swapping visible groups preserves missing groups in the saved order.
        check("Quota group order: SwapGroupOrder preserves absent groups when swapping visible neighbors",
            QuotaRing.SwapGroupOrder(["A", "B", "C", "D"], ["A", "C", "D"], 1, 2).SequenceEqual(["A", "B", "D", "C"])
            && QuotaRing.SwapGroupOrder([], ["A", "B", "C"], 0, 1).SequenceEqual(["B", "A", "C"]));
        // A group dragged several places passes its neighbours one by one; groups absent now keep their places.
        check("Quota group order: MoveGroupOrder moves a visible group across several places and keeps absent groups where they were",
            QuotaRing.MoveGroupOrder(["A", "B", "C", "D"], ["A", "C", "D"], 0, 2).SequenceEqual(["C", "B", "D", "A"])
            && QuotaRing.MoveGroupOrder([], ["A", "B", "C"], 2, 0).SequenceEqual(["C", "A", "B"])
            && QuotaRing.MoveGroupOrder(["A", "B"], ["A", "B"], 1, 1).SequenceEqual(["A", "B"])
            && QuotaRing.MoveGroupOrder(["A", "B"], ["A", "B"], 0, 5).SequenceEqual(["A", "B"]));
    }
}
