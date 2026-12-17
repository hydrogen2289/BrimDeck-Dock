using BrimDeck.Core;

// ModelUsage filtering/aggregation and UsageTrend daily/hourly/stacked charts (absorbs ModelUsageTests).
internal static class UsageTrendTests
{
    internal static void Run(Action<string, bool> check)
    {
        var today = new DateTime(2026, 11, 17);
        var range = new UsageDateRange(today.AddDays(-2), today);
        TokenEntry Entry(DateTime day, long tokens, decimal? cost = null) =>
            new("k", new DateTimeOffset(day.AddHours(12)), "model", tokens, 0, 0, 0, 0, cost);

        var entries = new[]
        {
            Entry(today.AddDays(-2), 100, 1.5m),
            Entry(today.AddDays(-2), 50, 0.5m),
            Entry(today, 200, 2m),
            Entry(today.AddDays(-5), 999, 9m),
        };
        var days = UsageTrend.Days(entries, range, list => list.Sum(e => e.ReportedCostUsd ?? 0));
        var weekDays = UsageTrend.Days([], UsageDateRange.Recent(7, today));
        var single = UsageDateRange.Recent(1, today);
        check("UsageTrend.Days fills local days with zeros, ignores out-of-range entries, and handles empty/1-day ranges",
            days.Count == 3 && days[0] is { Tokens: 150, Cost: 2.0m } && days[1] is { Tokens: 0, Cost: 0m } && days[2] is { Tokens: 200, Cost: 2.0m }
            && days.Sum(d => d.Tokens) == entries.Where(e => range.Contains(e.Time)).Sum(e => e.Total)
            && weekDays.Count == 7 && weekDays.All(d => d.Tokens == 0 && d.Cost == 0) && weekDays[0].Start == today.AddDays(-6)
            && UsageTrend.Days([Entry(today, 10)], single).Single() is { Tokens: 10 }
            && UsageTrend.Days([Entry(today.AddDays(-1), 10)], single).Single() is { Tokens: 0 });

        var priced = new CostSummary(1.25m, 1, 0, 0);
        var unpriced = new CostSummary(0, 0, 0, 2);
        var mixed = new CostSummary(0.80m, 1, 0, 1);
        var marked = UsageTrend.Days(
            [Entry(today.AddDays(-2), 10), Entry(today.AddDays(-1), 20), Entry(today, 30)], range,
            list => list.Count == 0 ? new CostSummary(0, 0, 0, 0) : list[0].Time.Date == today.AddDays(-2) ? priced : list[0].Time.Date == today.AddDays(-1) ? unpriced : mixed);
        check("UsageTrend preserves unpriced counts and computes known/unknown/mixed peaks",
            marked[0] is { Cost: 1.25m, Unpriced: 0 } && marked[1] is { Tokens: 20, Cost: 0, Unpriced: 2 } && marked[2] is { Cost: 0.80m, Unpriced: 1 }
            && UsageTrend.Peak([new(today, 10, 1.25m), new(today.AddDays(1), 0, 0m)]) is { Tokens: 10, Cost: 1.25m, Unpriced: 0 }
            && UsageTrend.Peak([new(today, 20, 0m, 3), new(today.AddDays(1), 5, 0m, 1)]) is { Tokens: 20, Cost: 0m, Unpriced: 4 }
            && UsageTrend.Peak([new(today, 10, 1.25m), new(today.AddDays(1), 30, 0.80m, 2)]) is { Tokens: 30, Cost: 1.25m, Unpriced: 2 });

        var (gap, bar) = UsageTrend.Layout(365, 300);
        check("UsageTrend chart layout fits a full year in a narrow panel",
            bar > 0 && UsageTrend.GraphPad + 364 * (bar + gap) + bar <= 300 - UsageTrend.GraphPad + 1e-9);

        var claude = UsageTrend.Days([Entry(today.AddDays(-2), 100, 1m), Entry(today, 30, 0.5m)], range, list => list.Sum(e => e.ReportedCostUsd ?? 0));
        var codex = UsageTrend.Days([Entry(today, 70, 0.25m)], range, list => list.Sum(e => e.ReportedCostUsd ?? 0));
        var stacked = UsageTrend.Sum([claude, codex]);
        check("UsageTrend.Sum stacks multiple applications day by day",
            stacked.Count == 3 && stacked[0] is { Tokens: 100, Cost: 1m } && stacked[1] is { Tokens: 0, Cost: 0m } && stacked[2] is { Tokens: 100, Cost: 0.75m }
            && UsageTrend.Sum([]).Count == 0);

        CostSummary Zero(IReadOnlyList<TokenEntry> _) => new(0, 0, 0, 0);
        var earlier = UsageTrend.Points([Entry(today.AddDays(-2), 40), Entry(today.AddDays(-1).AddHours(-12).AddMinutes(30), 5)], range, true, Zero, today.AddDays(5));
        var hours = UsageTrend.Points([Entry(today, 7)], single, true, Zero, today.AddHours(14).AddMinutes(20));
        check("UsageTrend hourly points cover past ranges completely and stop at the current hour of today",
            earlier.Count == 72 && earlier[12] is { Tokens: 40 } && earlier[24] is { Tokens: 5 } && earlier.Sum(p => p.Tokens) == 45
            && hours.Count == 15 && hours[^1].Start == today.AddHours(14) && hours[12] is { Tokens: 7 });

        // ModelUsage filtering and date-range contracts (merged from ModelUsageTests).
        var localToday = DateTime.Today;
        TokenEntry UsageRow(DateTime date, long input, decimal? cost = null) => new("same-key", new DateTimeOffset(date), "same-model", input, 20, 3, 7, 40, cost);
        var first = new ProviderSnapshot(ProviderId.Claude) { UsageAvailable = true, Entries = [UsageRow(localToday, 100, 1m), UsageRow(localToday.AddDays(1).AddTicks(-1), 200, 2m), UsageRow(localToday.AddDays(-1), 300), UsageRow(localToday.AddDays(1), 400)] };
        var second = new ProviderSnapshot(ProviderId.Cursor) { UsageAvailable = true, Entries = [UsageRow(localToday.AddHours(8), 500, 9m)] };
        var dayRange = new UsageDateRange(localToday, localToday);
        var result = ModelUsage.Filter([first, second], new HashSet<ProviderId> { ProviderId.Claude, ProviderId.Cursor }, dayRange);
        var onlyCursor = ModelUsage.Filter([first, second], new HashSet<ProviderId> { ProviderId.Cursor }, dayRange);
        check("ModelUsage keeps apps separate, filters by local day boundaries and app set, and preserves disjoint token totals & costs",
            result.Rows.Count == 2 && result.Rows.Single(r => r.Provider == ProviderId.Claude).Entries.Count == 2
            && result.Entries.Count == 3 && result.Entries.Sum(t => t.Input) == 800 && result.Entries.Sum(t => t.Total) == 1010
            && result.Entries.Sum(t => t.CacheWrite + t.CacheWriteHour) == 30 && result.Entries.Sum(t => t.ReportedCostUsd) == 12m
            && onlyCursor.Rows.Count == 1 && onlyCursor.Entries.Sum(t => t.Total) == 570);

        bool invalid = false;
        try { _ = new UsageDateRange(localToday, localToday.AddDays(-1)); } catch (ArgumentException) { invalid = true; }
        var missing = new ProviderSnapshot(ProviderId.Codex);
        first.UsageStart = localToday;
        var unloaded = ModelUsage.Filter([first], new HashSet<ProviderId> { ProviderId.Claude }, UsageDateRange.Recent(30, localToday));
        first.UsageStart = localToday.AddDays(-30); first.UsageComplete = false;
        check("ModelUsage rejects inverted ranges and marks unavailable, unloaded, or partially read providers incomplete",
            invalid && UsageDateRange.Recent(7, localToday).Start == localToday.AddDays(-6)
            && ModelUsage.Filter([missing], new HashSet<ProviderId> { ProviderId.Codex }, dayRange).IncompleteProviders.Contains(ProviderId.Codex)
            && unloaded.IncompleteProviders.Contains(ProviderId.Claude)
            && ModelUsage.Filter([first], new HashSet<ProviderId> { ProviderId.Claude }, dayRange).IncompleteProviders.Count == 1);
    }
}
