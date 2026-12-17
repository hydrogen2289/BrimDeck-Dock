using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BrimDeck.Core;

// One reading of a merged Cursor plan's weekly included usage: the amount used (UsedCents) held from First to Last within
// the week that began at PeriodStart. Tokens is the included tokens of that week, by kind (input, output, cache read, cache
// write), up to a moment between First and Last that no record came shortly before (CursorPrices.Cutoff, kept as Cutoff),
// filled in once the records up to it are known: the week's amount stood at UsedCents then. Checked marks a reading that is no longer looked at: a later one has begun, and it was
// either used or had no such moment.
public sealed record CursorSpendSample(DateTimeOffset PeriodStart, long UsedCents, DateTimeOffset First, DateTimeOffset Last)
{
    public long[]? Tokens { get; init; }
    public DateTimeOffset? Cutoff { get; init; }
    public bool Checked { get; init; }
}

// A merged Cursor plan prices nothing per record: its billing items charge included usage at zero, and only the week's
// included usage as a whole has an amount (usage-status, whole cents). The amount at each usable reading, and zero at the
// start of the week, fix what the records between two such moments cost together; that is shared out among them (Costs).
// Each reading is also the sum of the week's included tokens up to then times a fixed price per token kind, so readings
// over time, across weeks, fix those prices by least squares, as Pricing.FromReported does with per-record amounts; once
// known, they decide each record's share and price records outside any two readings. Readings and prices are kept on
// disk, because the amount starts again from zero every week and the readings of a week cannot be had later.
public sealed class CursorPrices
{
    public const string FileName = "cursor-prices.json";
    // Readings older than this are dropped, so prices that changed are soon worked out again.
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(28);
    // The amount trails the records: a moment counts only when no record came within this time before it.
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(3);
    // A reading's records are taken as complete once a day read this long after the reading has them.
    public static readonly TimeSpan RecordsLate = TimeSpan.FromMinutes(10);
    // Below this amount, whole-cent rounding fits any prices.
    public const long MinimumCents = 20;
    private const int MaxSamples = 5000;

    private sealed record Stored(string? Account, List<StoredSample?>? Samples, StoredPrices? Prices);
    private sealed record StoredSample(DateTimeOffset PeriodStart, long UsedCents, DateTimeOffset First, DateTimeOffset Last, long[]? Tokens, bool Checked, DateTimeOffset? Cutoff = null);
    private sealed record StoredPrices(decimal Input, decimal Output, decimal? CacheRead, decimal? CacheWrite);

    private readonly string? _path;
    private string _account = "";
    private bool _loaded, _changed, _fitDirty = true;
    public List<CursorSpendSample> Samples { get; private set; } = [];
    public TokenPrices? Prices { get; private set; }

    public CursorPrices(string? path) => _path = path;

    // A one-way hash of the account id, enough to tell two accounts apart without naming either.
    public static string AccountHash(string account) => string.IsNullOrWhiteSpace(account) ? ""
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("BrimDeck Cursor account\n" + account.Trim())))[..32];

    // Switches to the account, reading what the file keeps for it; another account's readings are dropped.
    public void Use(string account)
    {
        var hash = AccountHash(account);
        if (_loaded && hash == _account) return;
        _loaded = true; _account = hash; Samples = []; Prices = null; _fitDirty = true;
        if (hash.Length == 0 || _path is null) return;
        try
        {
            if (!File.Exists(_path)) return;
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path));
            if (stored?.Account != hash) return;
            // A reading kept unused, or used without its moment (as earlier versions kept them), is looked at again.
            Samples = (stored.Samples ?? []).Where(s => s is not null && s.UsedCents >= 0 && s.Last >= s.First && (s.Tokens is null || s.Tokens.Length == 4))
                .Select(s => s!.Tokens is not null && s.Cutoff is not null
                    ? new CursorSpendSample(s.PeriodStart, s.UsedCents, s.First, s.Last) { Tokens = s.Tokens, Cutoff = s.Cutoff, Checked = s.Checked }
                    : new CursorSpendSample(s.PeriodStart, s.UsedCents, s.First, s.Last)).OrderBy(s => s.First).ToList();
            if (stored.Prices is { } p && p.Input >= 0 && p.Output >= 0) Prices = new(p.Input, p.Output, p.CacheRead, p.CacheWrite, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    // A new reading extends the last one while the week and the amount stay the same.
    public void Add(DateTimeOffset periodStart, long usedCents, DateTimeOffset time)
    {
        if (_account.Length == 0) return;
        var last = Samples.Count > 0 ? Samples[^1] : null;
        if (last is not null && last.PeriodStart == periodStart && last.UsedCents == usedCents && time >= last.Last && !last.Checked)
            Samples[^1] = last with { Last = time };
        else Samples.Add(new(periodStart, usedCents, time, time));
        _changed = true;
    }

    // Fills in the tokens of each reading whose records are known, then works out the prices again. entries are the
    // included records (no amount of their own) of the days in covered, each with the time that day was last read.
    public void Update(IReadOnlyCollection<TokenEntry> entries, Func<DateTimeOffset, DateTimeOffset, bool> covered, DateTimeOffset now)
    {
        if (_account.Length == 0) return;
        bool samplesChanged = false;
        int before = Samples.Count;
        int dropped = Samples.RemoveAll(s => now - s.Last > KeepFor);
        if (dropped > 0) samplesChanged = true;
        if (Samples.Count > MaxSamples) { Samples.RemoveRange(0, Samples.Count - MaxSamples); samplesChanged = true; }
        _changed |= Samples.Count != before;
        var sorted = CopySorted(entries);
        var times = new DateTimeOffset[sorted.Length];
        for (int i = 0; i < sorted.Length; i++) times[i] = sorted[i].Time;
        for (int i = 0; i < Samples.Count; i++)
        {
            var sample = Samples[i];
            // The newest reading may still be extended, so it is worked out again on each update and never marked checked;
            // an earlier one is worked out once the records up to its end have had time to arrive.
            bool newest = i == Samples.Count - 1;
            if (sample.Checked || !newest && now - sample.Last < RecordsLate) continue;
            // Records reach the billing items late, so the moment is one whose records have had time to arrive.
            var cutoff = Cutoff(sample, times, now - RecordsLate);
            if (cutoff is { } moment && !covered(sample.PeriodStart, moment)) continue;
            long[]? tokens = null;
            if (cutoff is { } at)
            {
                long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
                int startIdx = LowerBound(times, sample.PeriodStart);
                for (int j = startIdx; j < sorted.Length && sorted[j].Time <= at; j++)
                {
                    var e = sorted[j];
                    input += e.Input; output += e.Output; cacheRead += e.CacheRead; cacheWrite += e.CacheWrite + e.CacheWriteHour;
                }
                tokens = [input, output, cacheRead, cacheWrite];
            }
            if (newest && cutoff == sample.Cutoff && (tokens is null ? sample.Tokens is null : sample.Tokens is not null && tokens.SequenceEqual(sample.Tokens))) continue;
            Samples[i] = sample with { Checked = !newest, Tokens = tokens, Cutoff = tokens is null ? null : cutoff };
            _changed = true;
            samplesChanged = true;
        }
        if (samplesChanged || _fitDirty)
        {
            _fitDirty = false;
            var rows = new List<(long[] Tokens, double Cents)>();
            foreach (var s in Samples) if (s.Tokens is not null) rows.Add((s.Tokens, (double)s.UsedCents));
            if (Fit(rows) is { } prices && prices != Prices)
            { Prices = prices; _changed = true; }
        }
    }

    // The latest moment from First to Last, and no later than latest, that no record came within Settle before: the amount
    // held then, and every record up to it was in it. Null when records came all through the reading. times are the records'
    // times in order.
    public static DateTimeOffset? Cutoff(CursorSpendSample sample, IReadOnlyList<DateTimeOffset> times, DateTimeOffset latest)
    {
        var moment = sample.Last < latest ? sample.Last : latest;
        while (moment >= sample.First)
        {
            // The earliest record within Settle before the moment; the moment moves to just before it.
            int index = After(times, moment - Settle);
            if (index >= times.Count || times[index] > moment) return moment;
            moment = times[index].AddTicks(-1);
        }
        return null;
    }

    // The index of the first time >= the given one.
    private static int LowerBound(IReadOnlyList<DateTimeOffset> times, DateTimeOffset time)
    {
        int low = 0, high = times.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (times[middle] < time) low = middle + 1; else high = middle;
        }
        return low;
    }

    // The index of the first time after the given one.
    private static int After(IReadOnlyList<DateTimeOffset> times, DateTimeOffset time)
    {
        int low = 0, high = times.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (times[middle] <= time) low = middle + 1; else high = middle;
        }
        return low;
    }

    private static int After(TokenEntry[] entries, DateTimeOffset time)
    {
        int low = 0, high = entries.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (entries[middle].Time <= time) low = middle + 1; else high = middle;
        }
        return low;
    }

    private static TokenEntry[] CopySorted(IReadOnlyCollection<TokenEntry> entries)
    {
        var sorted = new TokenEntry[entries.Count];
        int i = 0;
        foreach (var entry in entries) sorted[i++] = entry;
        Array.Sort(sorted, static (a, b) => a.Time.CompareTo(b.Time));
        return sorted;
    }

    // The amount of each included record, in USD, by key. Within a week, the amount added between two usable readings (the
    // first from zero at the week's start) is shared out among the records between their moments, in proportion to their
    // cost at the worked-out prices, or to their tokens until there are prices. A record after the week's last usable
    // reading, or in a week without one, is priced at the worked-out prices, and has no amount until there are some.
    public Dictionary<string, decimal> Costs(IReadOnlyCollection<TokenEntry> entries)
    {
        var costs = new Dictionary<string, decimal>(entries.Count);
        if (entries.Count == 0) return costs;
        var sorted = CopySorted(entries);
        foreach (var week in Samples.Where(s => s.Tokens is not null && s.Cutoff is not null).GroupBy(s => s.PeriodStart))
        {
            var marks = week.Select(s => (Time: s.Cutoff!.Value, Cents: (decimal)s.UsedCents)).OrderBy(m => m.Time).Prepend((Time: week.Key.AddTicks(-1), Cents: 0m)).ToList();
            decimal reached = 0;
            int idx = After(sorted, marks[0].Time);
            for (int k = 1; k < marks.Count; k++)
            {
                // The amount only grows; a reading below an earlier one adds nothing.
                decimal added = Math.Max(0, marks[k].Cents - reached);
                reached = Math.Max(reached, marks[k].Cents);
                if (marks[k].Time <= marks[k - 1].Time) continue;
                while (idx < sorted.Length && sorted[idx].Time <= marks[k - 1].Time) idx++;
                int lo = idx;
                while (idx < sorted.Length && sorted[idx].Time <= marks[k].Time) idx++;
                int hi = idx;
                if (lo >= hi) continue;
                decimal weights = 0;
                for (int j = lo; j < hi; j++) weights += Weight(sorted[j]);
                if (weights <= 0) continue;
                decimal dollars = added / 100;
                for (int j = lo; j < hi; j++)
                {
                    var entry = sorted[j];
                    costs[entry.Key] = dollars * Weight(entry) / weights;
                }
            }
        }
        foreach (var entry in sorted)
            if (!costs.ContainsKey(entry.Key) && Cost(entry) is { } cost) costs[entry.Key] = cost;
        return costs;
    }

    private decimal Weight(TokenEntry entry) => Cost(entry) ?? entry.Total;

    // The amount of an included record at the worked-out prices; null until there are prices.
    public decimal? Cost(TokenEntry entry) => Prices is not { } p ? null
        : entry.Input * p.Input + entry.Output * p.Output + entry.CacheRead * (p.CacheRead ?? 0) + (entry.CacheWrite + entry.CacheWriteHour) * (p.CacheWrite ?? 0);

    // Written whole and then moved into place, so an exit midway never leaves half a file. A failed write keeps the previous file.
    public void Save()
    {
        if (!_changed || _path is null || _account.Length == 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var stored = new Stored(_account, Samples.Select(s => (StoredSample?)new StoredSample(s.PeriodStart, s.UsedCents, s.First, s.Last, s.Tokens, s.Checked, s.Cutoff)).ToList(),
                Prices is { } p ? new StoredPrices(p.Input, p.Output, p.CacheRead, p.CacheWrite) : null);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored));
            File.Move(temporary, _path, true);
            _changed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Prices in USD per token from readings of (tokens by kind, amount in cents). Kinds that share their records in nearly
    // the same proportions cannot be told apart; a small ridge term then splits them evenly rather than failing, which
    // still prices each record close to its share. Each kind's price must be zero or more, so every subset of kinds is
    // tried and the best fit with none below zero is kept. The fit must reproduce every reading to within its rounding
    // to whole cents and a small share; otherwise the prices are not fixed and none are given.
    public static TokenPrices? Fit(IReadOnlyList<(long[] Tokens, double Cents)> rows)
    {
        if (rows.Count == 0) return null;
        double maxCents = double.MinValue;
        long max0 = 0, max1 = 0, max2 = 0, max3 = 0;
        var distinct = new HashSet<(long, long, long, long)>();
        for (int r = 0; r < rows.Count; r++)
        {
            var (t, c) = rows[r];
            if (c > maxCents) maxCents = c;
            if (t[0] > max0) max0 = t[0];
            if (t[1] > max1) max1 = t[1];
            if (t[2] > max2) max2 = t[2];
            if (t[3] > max3) max3 = t[3];
            distinct.Add((t[0], t[1], t[2], t[3]));
        }
        if (maxCents < MinimumCents) return null;
        Span<long> maxes = [max0, max1, max2, max3];
        var usedList = new List<int>(4);
        for (int c = 0; c < 4; c++) if (maxes[c] > 0) usedList.Add(c);
        int m = usedList.Count;
        if (m == 0 || distinct.Count < m + 2) return null;
        var used = usedList.ToArray();
        var scale = new double[m];
        for (int i = 0; i < m; i++) scale[i] = maxes[used[i]];

        // Build full m x m normal matrix (X^T X) and X^T y once, then slice per active subset mask.
        var xtx = new double[m, m];
        var xty = new double[m];
        Span<double> x = stackalloc double[4];
        for (int r = 0; r < rows.Count; r++)
        {
            var (tokens, cents) = rows[r];
            for (int i = 0; i < m; i++) x[i] = tokens[used[i]] / scale[i];
            for (int i = 0; i < m; i++)
            {
                double xi = x[i];
                for (int j = i; j < m; j++) xtx[i, j] += xi * x[j];
                xty[i] += xi * cents;
            }
        }
        for (int i = 0; i < m; i++)
            for (int j = 0; j < i; j++) xtx[i, j] = xtx[j, i];

        double[]? best = null; double bestError = double.MaxValue;
        Span<int> active = stackalloc int[4];
        Span<double> solved = stackalloc double[4];
        var prices = new double[m];
        for (int mask = 1; mask < 1 << m; mask++)
        {
            int k = 0;
            for (int i = 0; i < m; i++) if ((mask & 1 << i) != 0) active[k++] = i;
            if (!SolveFromNormal(xtx, xty, active[..k], solved[..k])) continue;
            bool neg = false;
            for (int i = 0; i < k; i++) if (solved[i] < 0) { neg = true; break; }
            if (neg) continue;
            Array.Clear(prices);
            for (int i = 0; i < k; i++) prices[active[i]] = solved[i];
            double error = 0;
            for (int r = 0; r < rows.Count; r++)
            {
                double diff = Predict(rows[r].Tokens, used, scale, prices) - rows[r].Cents;
                error += diff * diff;
            }
            if (error < bestError) { bestError = error; best = (double[])prices.Clone(); }
        }
        if (best is null) return null;
        for (int r = 0; r < rows.Count; r++)
            if (Math.Abs(Predict(rows[r].Tokens, used, scale, best) - rows[r].Cents) > 1 + 0.03 * rows[r].Cents) return null;
        decimal? Price(int kind) => Array.IndexOf(used, kind) is var i and >= 0 ? (decimal)Math.Round(best[i] / scale[i] / 100 * 1e12) / 1e12m : null;
        return new(Price(0) ?? 0, Price(1) ?? 0, Price(2), Price(3), null);
    }

    private static double Predict(long[] tokens, int[] used, double[] scale, double[] prices)
    {
        double sum = 0;
        for (int i = 0; i < used.Length; i++) sum += tokens[used[i]] / scale[i] * prices[i];
        return sum;
    }

    // Least squares over the active kinds from the precomputed normal matrix, with a ridge term of a millionth of the
    // largest diagonal entry.
    private static bool SolveFromNormal(double[,] xtx, double[] xty, ReadOnlySpan<int> active, Span<double> solved)
    {
        int k = active.Length;
        Span<double> a = stackalloc double[k * (k + 1)];
        int stride = k + 1;
        double maxDiag = 0;
        for (int i = 0; i < k; i++)
        {
            int ai = active[i];
            for (int j = 0; j < k; j++) a[i * stride + j] = xtx[ai, active[j]];
            a[i * stride + k] = xty[ai];
            double d = a[i * stride + i];
            if (d > maxDiag) maxDiag = d;
        }
        double ridge = 1e-6 * maxDiag;
        if (ridge <= 0) return false;
        for (int i = 0; i < k; i++) a[i * stride + i] += ridge;
        for (int p = 0; p < k; p++)
        {
            int pivot = p;
            for (int r = p + 1; r < k; r++) if (Math.Abs(a[r * stride + p]) > Math.Abs(a[pivot * stride + p])) pivot = r;
            if (pivot != p)
                for (int c = 0; c <= k; c++) (a[p * stride + c], a[pivot * stride + c]) = (a[pivot * stride + c], a[p * stride + c]);
            for (int r = 0; r < k; r++)
                if (r != p)
                {
                    double f = a[r * stride + p] / a[p * stride + p];
                    for (int c = p; c <= k; c++) a[r * stride + c] -= f * a[p * stride + c];
                }
        }
        for (int i = 0; i < k; i++) solved[i] = a[i * stride + k] / a[i * stride + i];
        return true;
    }
}
