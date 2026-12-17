using BrimDeck.Core;

// 天气缓存与逐时历史：TTL/磁盘恢复、Fresh/Cached 作用域、同键并发合并、失败退回过期副本，以及逐时历史与实况补齐。
static class WeatherCacheTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class HourlySource : IWeatherSource
    {
        public WeatherSourceInfo Info { get; } = new("test-hourly", "Test", [WeatherDomain.Hourly]);
        public List<HourPoint> Hours { get; set; } = [];
        public bool CanServe(City city, WeatherSettings settings) => true;
        public Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
            => Task.FromResult<WeatherPart?>(new WeatherPart { Hours = Hours });
    }

    private sealed class CurrentHourlySource : IWeatherSource
    {
        public WeatherSourceInfo Info { get; } = new("test-current-hourly", "Test", [WeatherDomain.Current, WeatherDomain.Hourly]);
        public List<HourPoint> Hours { get; set; } = [];
        public CurrentPart? Current { get; set; }
        public bool CanServe(City city, WeatherSettings settings) => true;
        public Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
            => Task.FromResult<WeatherPart?>(new WeatherPart { Hours = Hours, Current = Current?.Copy() });
    }

    public static async Task Run(Action<string, bool> check)
    {
        string originalRoot = WeatherFiles.Root;
        string root = Path.Combine(Path.GetTempPath(), "brimdeck-weather-tests-" + Guid.NewGuid().ToString("N"));
        WeatherFiles.UseRoot(root);
        string ns = "test-" + Guid.NewGuid().ToString("N");
        try
        {
            var now = new DateTimeOffset(2026, 1, 31, 23, 59, 59, TimeSpan.Zero);
            var clock = new FixedClock(now);
            Task<WeatherSnapshot> FetchWeather(City city, string sourceId) =>
                WeatherAggregator.FetchAsync(city, new(), sourceId, CancellationToken.None, null, clock);
            var previousSource = WeatherSources.All[0];
            var source = new HourlySource();
            try
            {
                WeatherSources.All[0] = source;
                var city = new City("Wuhan", 30.5, 114.3, "station") { TimeZoneId = "UTC" };
                var start = now.UtcDateTime;
                source.Hours = Enumerable.Range(0, 48).Select(i => new HourPoint
                {
                    Time = start.AddHours(i).ToString("yyyy-MM-ddTHH:00", System.Globalization.CultureInfo.InvariantCulture),
                    Temperature = i
                }).ToList();
                var firstForecast = await FetchWeather(city, source.Info.Id);
                var moved = city with { Latitude = 30.50001 };
                var saved = WeatherHourHistory.Read(WeatherHourHistory.Key(moved, source.Info.Id));
                source.Hours = source.Hours.Skip(1).ToList();
                var refreshed = await FetchWeather(moved, source.Info.Id);
                var laterNight = start.Date.AddDays(2).AddHours(21);
                source.Hours = [new HourPoint { Time = laterNight.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture), Code = 61 }];
                var extended = await FetchWeather(city, source.Info.Id);
                check("Hourly history persists 48 forecast points, recovers missing first hour on relocation, and derives NightCode beyond 24h",
                    firstForecast.Hours.Length == 48 && saved.Count == 48
                    && refreshed.Hours[0].Temperature == firstForecast.Hours[0].Temperature && refreshed.Hours[0].Temperature.HasValue
                    && extended.Days.Single(day => day.Date == WeatherClock.DateKey(laterNight)).NightCode == 61);
            }
            finally { WeatherSources.All[0] = previousSource; }

            // 逐小时从下一整点开始的来源：当前小时用同一来源实况补齐（超过 1 小时的旧实况不补）；已过去的预报保留，实况只补空白小时。
            var sameSource = new CurrentHourlySource();
            try
            {
                WeatherSources.All[0] = sameSource;
                var city = new City("Hangzhou", 30.3, 120.2, "station-now") { TimeZoneId = "UTC" };
                var hourStart = now.UtcDateTime.Date.AddHours(now.Hour);
                string Key(DateTime time) => time.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture);
                sameSource.Hours = Enumerable.Range(1, 48).Select(i => new HourPoint { Time = Key(hourStart.AddHours(i)), Temperature = i, Code = 1 }).ToList();
                sameSource.Current = new CurrentPart { ObservedAt = now, Temperature = 21, Code = 3 };
                var snapshot = await FetchWeather(city, sameSource.Info.Id);

                var historyKey = WeatherHourHistory.Key(city, sameSource.Info.Id);
                var past = hourStart.AddHours(-5);
                var ahead = hourStart.AddHours(2);
                var gap = hourStart.AddHours(-2);
                WeatherHourHistory.Record(historyKey, [new HourPoint { Time = Key(past), Temperature = 9, Code = 2 }], Key(past));
                await FetchWeather(city, sameSource.Info.Id);
                WeatherHourHistory.Fill(historyKey, new HourPoint { Time = Key(past), Temperature = 30, Code = 7 }, Key(hourStart));
                WeatherHourHistory.Fill(historyKey, new HourPoint { Time = Key(ahead), Temperature = 30, Code = 7 }, Key(hourStart));
                WeatherHourHistory.Fill(historyKey, new HourPoint { Time = Key(gap), Temperature = 30, Code = 7 }, Key(gap));
                var filled = WeatherHourHistory.Read(historyKey);

                sameSource.Current = new CurrentPart { ObservedAt = now.AddHours(-3), Temperature = 5, Code = 9 };
                var oldReading = await FetchWeather(city with { Name = "Ningbo", LocationId = "station-stale" }, sameSource.Info.Id);
                check("Current hour fills from fresh same-source observation, rejects stale >1h observation, and preserves recorded forecast hours",
                    snapshot.Hours[0].Time == Key(hourStart) && snapshot.Hours[0].Code == 3 && snapshot.Hours[0].Temperature == 21
                    && filled.TryGetValue(Key(past), out var pastHour) && pastHour.Code == 2 && filled[Key(ahead)].Code == 1
                    && filled.TryGetValue(Key(gap), out var gapHour) && gapHour.Code == 7
                    && !oldReading.Hours[0].HasData());
            }
            finally { WeatherSources.All[0] = previousSource; }

            int calls = 0;
            Task<string?> Fetch(CancellationToken _) { Interlocked.Increment(ref calls); return Task.FromResult<string?>("v1"); }
            var first = await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
            var second = await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
            WeatherCache.ReleaseMemory();
            var reloaded = await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
            check("Weather cache: TTL hit and disk reload after ReleaseMemory avoid refetching",
                first == "v1" && second == "v1" && reloaded == "v1" && calls == 1);

            calls = 0;
            string? bypassed;
            using (WeatherCache.Fresh())
            {
                bypassed = await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
                using (WeatherCache.Cached())
                    await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
                await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
            }
            await WeatherCache.GetAsync(ns, "ttl", TimeSpan.FromMinutes(10), Fetch, CancellationToken.None);
            check("Weather cache: Fresh bypasses TTL, nested Cached restores TTL temporarily, and exit restores caching",
                bypassed == "v1" && calls == 2);

            calls = 0;
            async Task<string?> Slowly(CancellationToken _) { Interlocked.Increment(ref calls); await Task.Delay(60); return "shared"; }
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                WeatherCache.GetAsync(ns, "single-flight", TimeSpan.FromMinutes(10), Slowly, CancellationToken.None)));
            using (WeatherCache.Fresh())
            {
                var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                int requests = 0;
                Task<string?> ManualFetch(CancellationToken _) { requests++; return release.Task; }
                var leading = WeatherCache.GetAsync(ns, "parallel-refresh", TimeSpan.Zero, ManualFetch, CancellationToken.None);
                var waiting = WeatherCache.GetAsync(ns, "parallel-refresh", TimeSpan.Zero, ManualFetch, CancellationToken.None);
                release.SetResult("updated");
                var results = await Task.WhenAll(leading, waiting);
                check("Weather cache: single-flights concurrent callers and overlapping manual refreshes",
                    concurrent.All(value => value == "shared") && calls == 1 && requests == 1 && results.All(value => value == "updated"));
            }

            calls = 0;
            await WeatherCache.GetAsync(ns, "stale", TimeSpan.FromMinutes(10), _ => { Interlocked.Increment(ref calls); return Task.FromResult<string?>("old"); }, CancellationToken.None);
            var stale = await WeatherCache.GetAsync(ns, "stale", TimeSpan.Zero, _ => { Interlocked.Increment(ref calls); return Task.FromResult<string?>(null); }, CancellationToken.None);
            var strict = await WeatherCache.GetAsync(ns, "stale", TimeSpan.Zero, _ => Task.FromResult<string?>(null), CancellationToken.None, allowStale: false);
            var badJsonStale = await WeatherCache.GetAsync<string>(ns, "stale", TimeSpan.Zero, _ => throw new System.Text.Json.JsonException(), CancellationToken.None, allowStale: true);
            var badJsonStrict = await WeatherCache.GetAsync<string>(ns, "stale", TimeSpan.Zero, _ => throw new System.Text.Json.JsonException(), CancellationToken.None, allowStale: false);
            check("Weather cache: failed or malformed refresh respects allowStale policy",
                stale == "old" && calls == 2 && strict is null && badJsonStale == "old" && badJsonStrict is null);
            await CheckTerrainAsync(check);
        }
        finally
        {
            WeatherFiles.UseRoot(originalRoot);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch { }
        }
        await WeatherAbroadTests.Run(check);
        await WeatherXiaomiTests.Run(check);
    }

    // Exercise the real disk cache in the same isolated directory as the other weather tests.
    private static async Task CheckTerrainAsync(Action<string, bool> check)
    {
        var previousClock = WeatherCache.Clock;
        var now = DateTimeOffset.UtcNow;
        var dem = new WeatherTerrainDem(500, 300, 900, 600, 0, 0, WeatherTerrainProfile.RidgeValidBit);
        var timeout = TimeSpan.FromSeconds(5);
        Task<WeatherTerrainDem?> Fetch(double lat, CancellationToken token = default)
            => WeatherTerrainService.FetchDemAsync(lat, 105.10, token).WaitAsync(timeout);
        try
        {
            WeatherCache.Clock = () => now;
            int calls = 0;
            WeatherTerrainService.FetchOverride = (_, _, _, _) =>
                Task.FromResult<WeatherTerrainDem?>(++calls == 1 ? null : dem);
            check("Terrain: synchronous failure allows a retry",
                await Fetch(35) is null && await Fetch(35) == dem && calls == 2);

            var gate = new TaskCompletionSource<WeatherTerrainDem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls = 0;
            WeatherTerrainService.FetchOverride = (_, _, _, ct) =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task.WaitAsync(ct);
            };
            using var first = new CancellationTokenSource();
            var a = Fetch(36, first.Token);
            var b = Fetch(36);
            first.Cancel();
            var cancelled = await a;
            gate.SetResult(dem);
            check("Terrain: one caller cancelling leaves the other caller's shared request running",
                cancelled is null && await b == dem && calls == 1);

            // Keep the cancelled request in InFlight until after the replacement has tried to join it.
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            calls = 0;
            WeatherTerrainService.FetchOverride = async (_, _, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    await finish.Task.WaitAsync(timeout);
                    ct.ThrowIfCancellationRequested();
                }
                return dem;
            };
            using var last = new CancellationTokenSource();
            var old = Fetch(37, last.Token);
            last.Cancel();
            var abandoned = await old;
            var replacement = Fetch(37);
            finish.SetResult();
            check("Terrain: a new waiter cannot join a cancelled request still unwinding",
                abandoned is null && await replacement == dem && calls == 2);

            calls = 0;
            var updated = dem with { CenterMeters = 580 };
            WeatherTerrainService.FetchOverride = (_, _, _, _) =>
                Task.FromResult<WeatherTerrainDem?>(++calls switch { 1 => dem, 2 => null, _ => updated });
            var original = await Fetch(38);
            now = now.AddDays(89);
            WeatherCache.ReleaseMemory();
            check("Terrain: release clears memory and reloading from disk preserves original age",
                original == dem && WeatherTerrainService.CachedDem(38, 105.10, out _) is null
                && await Fetch(38) == dem && calls == 1
                && WeatherTerrainService.CachedDem(38, 105.10, out bool fresh) == dem && fresh);
            now = now.AddDays(1);
            check("Terrain: at 90 days a failed refresh keeps stale relief visible and retryable",
                WeatherTerrainService.CachedDem(38, 105.10, out bool expired) == dem && !expired
                && await Fetch(38) == dem && calls == 2
                && WeatherTerrainService.CachedDem(38, 105.10, out bool refreshed) == dem && !refreshed);
            check("Terrain: recovery refreshes the expired sample and caches the new value",
                await Fetch(38) == updated && await Fetch(38) == updated && calls == 3
                && WeatherTerrainService.CachedDem(38, 105.10, out bool recovered) == updated && recovered);
        }
        finally
        {
            WeatherTerrainService.FetchOverride = null;
            WeatherCache.Clock = previousClock;
            WeatherCache.ReleaseMemory();
        }
    }
}
