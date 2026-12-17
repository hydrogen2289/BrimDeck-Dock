using System.Globalization;
using BrimDeck.Core;

// 小米天气来源、中国天气网格点实况与“自动”按地点选来源。
// 用 2026-12-01 录下的真实返回（Fixtures/xiaomi-*.json、weathercn-sk-dalang.json），不联网。
static class WeatherXiaomiTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeOpenMeteo : IWeatherSource
    {
        public int Calls, HourCalls;
        public WeatherSourceInfo Info { get; } = new(WeatherRoute.OpenMeteo, "Open-Meteo", [WeatherDomain.Current, WeatherDomain.Hourly, WeatherDomain.Daily]);
        public bool CanServe(City city, WeatherSettings settings) => true;
        public Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (need.Contains(WeatherDomain.Hourly)) Interlocked.Increment(ref HourCalls);
            return Task.FromResult<WeatherPart?>(new WeatherPart
            {
                Current = new CurrentPart { Temperature = 15, ObservedAt = DateTimeOffset.Now },
                Hours = need.Contains(WeatherDomain.Hourly) ? [new HourPoint { Time = "2000-01-01T00:00", Temperature = 1 }] : null
            });
        }
    }

    private static void Clear()
    {
        WeatherCache.ReleaseMemory();
        try { if (Directory.Exists(WeatherFiles.CacheRoot)) Directory.Delete(WeatherFiles.CacheRoot, true); }
        catch (IOException) { }
    }

    public static async Task Run(Action<string, bool> check)
    {
        string originalRoot = WeatherFiles.Root;
        string root = Path.Combine(Path.GetTempPath(), "brimdeck-weather-xiaomi-" + Guid.NewGuid().ToString("N"));
        WeatherFiles.UseRoot(root);
        string language = Loc.Language;
        var xiaomiGet = XiaomiSource.Get;
        var gridGet = WeatherCnGrid.Get;
        var routeGet = WeatherRoute.Get;
        var routeClock = WeatherRoute.Clock;
        var nwsGet = NwsSource.Get;
        var previousSource = WeatherSources.All[0];
        var cacheClock = WeatherCache.Clock;
        var minutesGet = OpenMeteoMinutes.Get;
        try
        {
            Loc.Use(Loc.Chinese);
            NwsSource.Get = (_, _) => Task.FromResult(new HttpResult(null, 400));
            Parsing(check);
            await Routes(check);
            await Together(check);
            await AheadAndPrecision(check);
        }
        finally
        {
            Loc.Use(language);
            XiaomiSource.Get = xiaomiGet;
            WeatherCnGrid.Get = gridGet;
            WeatherRoute.Get = routeGet;
            WeatherRoute.Clock = routeClock;
            NwsSource.Get = nwsGet;
            WeatherSources.All[0] = previousSource;
            WeatherCache.Clock = cacheClock;
            OpenMeteoMinutes.Get = minutesGet;
            WeatherRoute.Forget();
            Clear();
            WeatherFiles.UseRoot(originalRoot);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch { }
        }
    }

    private static void Parsing(Action<string, bool> check)
    {
        string all = Fixture("xiaomi-all-dalang.json"), hourly = Fixture("xiaomi-hourly-dalang.json");
        var at = DateTimeOffset.Parse("2026-12-01T00:29:57+08:00", CultureInfo.InvariantCulture);
        var grid = WeatherCnGrid.Parse(Fixture("weathercn-sk-dalang.json"), at)!;
        check("China Weather grid: parses temperature/humidity/wind/night-clear and rejects empty temperature",
            grid is { Temperature: 21.1, Humidity: 82, WindScale: 0, WindDir: "北风", WindDirDeg: 0, Code: 0, IsDay: false } && grid.ObservedAt == at
            && WeatherCnGrid.Parse("""{"WS":"","temp":""}""", at) is null);

        var part = XiaomiSource.Parse(all, hourly, grid, chinese: true)!;
        var now = part.Current!;
        var alone = XiaomiSource.Parse(all, hourly, null, chinese: true)!;
        check("Xiaomi current: merges grid temperature/humidity/wind with shifted feels-like and credit; falls back to Xiaomi alone without grid",
            now.Temperature == 21.1 && now.Humidity == 82 && now.WindScale == 0 && now.Code == 0 && now.IsDay == false
            && Math.Abs(now.FeelsLike!.Value - 22.1) < 1e-9 && now.PressureHpa == 1016 && now.Uv == 0 && now.VisibilityKm is null
            && part.Credits?.GetValueOrDefault(WeatherDomain.Current) == "中国天气网 + 小米天气"
            && alone.Current!.Temperature == 19 && alone.Current.Humidity == 79 && alone.Current.WindKmh == 5 && alone.Current.WindDirDeg == 129
            && alone.Current.ObservedAt == DateTimeOffset.Parse("2026-12-01T00:24:10+08:00", CultureInfo.InvariantCulture) && alone.Credits is null);

        var days = part.Days!;
        var today = days.First(day => day.Date == "2026-12-01");
        var hours = part.Hours!;
        check("Xiaomi forecast: parses yesterday + 14 days, 23 hours, day/night wind/AQI, and Chinese-only summary",
            days.Count == 15 && days[0] is { Date: "2026-11-30", HighC: 25, LowC: 18, Code: 0, NightCode: 2, Sunrise: "2026-11-30T06:48" }
            && today is { HighC: 26, LowC: 18, Code: 0, NightCode: 2, Sunrise: "2026-12-01T06:49", Sunset: "2026-12-01T17:39", RainProb: 0, Aqi: 78 }
            && days[2].WindMaxKmh == 4.89 && days[2].NightWindMaxKmh == 6.57 && days[2].NightWindDirDeg == 132.34
            && hours.Count == 23 && hours[0] is { Time: "2026-12-01T01:00", Temperature: 20, Code: 0, Aqi: 83, WindKmh: 5.73 } && hours[^1].Time == "2026-12-01T23:00"
            && part.Summary == "晴，云渐多，今天早晨6点钟后转至多云" && XiaomiSource.Parse(all, hourly, grid, chinese: false)!.Summary is null);

        var air = part.Air!;
        var minutes = part.Minutes!;
        check("Xiaomi air, minutes and empty warnings: parses cn-mee AQI/pollutants, 24x5m precipitation, and Chinese-only minute summary",
            air is { Aqi: 78, Level: 2, Standard: "cn-mee", Pm25: 46, Pm10: 88, Primary: null }
            && air.Pollutants["co"] == 0.8 && air.Pollutants["o3"] == 64 && air.Pollutants["no2"] == 45 && air.Pollutants["so2"] == 6
            && minutes.Count == 24 && minutes[0].Time == "2026-12-01T00:29+08:00" && minutes[1].Time == "2026-12-01T00:34+08:00"
            && minutes.All(p => p.SpanMinutes == 5 && p.Precip == 0)
            && part.MinuteSummary == "未来两小时不会下雨，您可以放心出门" && XiaomiSource.Parse(all, hourly, grid, chinese: false)!.MinuteSummary is null
            && part.Warnings is { Count: 0 });

        // 中江回归：橙色大雾预警、WMO 45、格点平移体感及缺失体感时不估算。
        string zhongjiang = Fixture("xiaomi-all-zhongjiang.json");
        var fog = XiaomiSource.Parse(zhongjiang, null, null, chinese: true)!;
        var warning = fog.Warnings!.Single();
        var cold = new CurrentPart { Temperature = 5.4, ObservedAt = at };
        var shifted = XiaomiSource.Parse(zhongjiang, null, cold, chinese: true)!.Current!;
        var noFeels = XiaomiSource.Parse(zhongjiang.Replace("\"current\":{\"feelsLike\":{\"unit\":\"℃\",\"value\":\"12\"},", "\"current\":{", StringComparison.Ordinal), null, cold, chinese: true)!.Current!;
        check("Xiaomi Zhongjiang: orange fog warning, WMO 45, grid-shifted feels-like with the grid's time, and null when Xiaomi lacks feels-like",
            warning is { Level: "orange", Type: "大雾", Title: "中江大雾橙色预警", Sender: "" }
            && warning.IssuedAt == DateTimeOffset.Parse("2026-12-01T00:05:00+08:00", CultureInfo.InvariantCulture)
            && WeatherText.Tone(warning) == WarningTone.Orange && fog.Current!.Code == 45
            && fog.Current is { Temperature: 7, FeelsLike: 12 }
            && shifted.Temperature == 5.4 && Math.Abs(shifted.FeelsLike!.Value - 10.4) < 1e-9 && shifted.ObservedAt == at
            && noFeels.Temperature == 5.4 && noFeels.FeelsLike is null);

        check("Xiaomi code mapping and response validation",
            XiaomiSource.CodeOf("0") == 0 && XiaomiSource.CodeOf("n00") == 0 && XiaomiSource.CodeOf("d01") == 2 && XiaomiSource.CodeOf("7") == 61
            && XiaomiSource.CodeOf("19") == 66 && XiaomiSource.CodeOf("53") == 5 && XiaomiSource.CodeOf("14") == 71 && XiaomiSource.CodeOf("99") is null && XiaomiSource.CodeOf("") is null
            && !XiaomiSource.Usable("all", """{"status":-1}""") && !XiaomiSource.Usable("all", "<html>")
            && XiaomiSource.Usable("all", all) && XiaomiSource.Usable("hourly", hourly));
    }

    private static async Task Routes(Action<string, bool> check)
    {
        var clock = DateTimeOffset.Parse("2026-12-01T09:00:00+08:00", CultureInfo.InvariantCulture);
        WeatherRoute.Clock = () => clock;
        int lookups = 0, status = 200;
        string? answer = Fixture("xiaomi-geo-dalang.json");
        WeatherRoute.Get = (_, _) => { lookups++; return Task.FromResult(new HttpResult(answer, status)); };
        var token = CancellationToken.None;

        var saved = new City("大朗镇 · 东莞市 · 广东省 · 中国", 22.94, 113.94, "101281601") { CountryCode = "CN" };
        var located = new City("当前位置", 22.94, 113.94);
        bool cnDirect = await WeatherRoute.SourceAsync(saved, WeatherSettings.AutoSource, token) == XiaomiSource.Id && lookups == 0
            && await WeatherRoute.SourceAsync(saved, "openmeteo", token) == "openmeteo"
            && await WeatherRoute.SourceAsync(saved, HeFengSource.Id, token) == HeFengSource.Id;
        bool cnLookedUp = await WeatherRoute.SourceAsync(located, WeatherSettings.AutoSource, token) == XiaomiSource.Id
            && await WeatherRoute.KeyAsync(located, token) == "weathercn:101281601" && lookups == 1;
        WeatherRoute.Forget();
        bool cnPersisted = await WeatherRoute.SourceAsync(located, WeatherSettings.AutoSource, token) == XiaomiSource.Id && lookups == 1;
        check("Route: CN code uses Xiaomi without lookup, explicit source stays, and coordinate lookup persists across restart",
            cnDirect && cnLookedUp && cnPersisted);

        answer = Fixture("xiaomi-geo-seattle.json");
        var seattle = new City("Seattle", 47.6062, -122.3321);
        var tokyo = new City("东京 · 东京都 · 日本", 35.68, 139.69) { CountryCode = "JP" };
        check("Route: accu: coordinate lookup and non-CN country codes route to Open-Meteo and cache",
            await WeatherRoute.SourceAsync(seattle, WeatherSettings.AutoSource, token) == "openmeteo"
            && await WeatherRoute.SourceAsync(seattle, WeatherSettings.AutoSource, token) == "openmeteo" && lookups == 2
            && await WeatherRoute.SourceAsync(tokyo, WeatherSettings.AutoSource, token) == "openmeteo" && lookups == 2);

        answer = null; status = -1;
        var away = new City("当前位置", 30.27, 120.15);
        bool failedFallback = await WeatherRoute.SourceAsync(away, WeatherSettings.AutoSource, token) == "openmeteo" && lookups == 3;
        clock = clock.AddMinutes(20);
        bool withinCooldown = await WeatherRoute.SourceAsync(away, WeatherSettings.AutoSource, token) == "openmeteo" && lookups == 3;
        answer = Fixture("xiaomi-geo-dalang.json"); status = 200;
        clock = clock.AddMinutes(11);
        bool retriedOk = await WeatherRoute.SourceAsync(away, WeatherSettings.AutoSource, token) == XiaomiSource.Id && lookups == 4;
        answer = "[]";
        var nowhere = new City("当前位置", 10.0, 10.0);
        await WeatherRoute.SourceAsync(nowhere, WeatherSettings.AutoSource, token);
        clock = clock.AddHours(2);
        await WeatherRoute.SourceAsync(nowhere, WeatherSettings.AutoSource, token);
        WeatherRoute.Pause(saved);
        bool pausedFallback = await WeatherRoute.SourceAsync(saved, WeatherSettings.AutoSource, token) == "openmeteo";
        clock = clock.AddMinutes(31);
        check("Route: failed lookup retries after 30m, empty lookup caches for a day, and Pause falls back to Open-Meteo for 30m",
            failedFallback && withinCooldown && retriedOk && lookups == 5
            && pausedFallback && await WeatherRoute.SourceAsync(saved, WeatherSettings.AutoSource, token) == XiaomiSource.Id);
    }

    private static async Task Together(Action<string, bool> check)
    {
        Clear();
        var settings = new WeatherSettings();
        var city = new City("大朗镇 · 东莞市 · 广东省 · 中国", 22.94, 113.94, "101281601") { CountryCode = "CN" };
        var fake = new FakeOpenMeteo();
        WeatherSources.All[0] = fake;
        int alls = 0, hourlies = 0, grids = 0;
        bool broken = false;
        XiaomiSource.Get = (url, _) =>
        {
            if (broken) return Task.FromResult(new HttpResult(null, -1));
            if (url.Contains("/weather/all?", StringComparison.Ordinal)) { Interlocked.Increment(ref alls); return Task.FromResult(new HttpResult(Fixture("xiaomi-all-dalang.json"), 200)); }
            Interlocked.Increment(ref hourlies);
            return Task.FromResult(new HttpResult(Fixture("xiaomi-hourly-dalang.json"), 200));
        };
        WeatherCnGrid.Get = (_, _) => { Interlocked.Increment(ref grids); return Task.FromResult(new HttpResult(Fixture("weathercn-sk-dalang.json"), 200)); };

        var fixtureClock = new FixedClock(DateTimeOffset.Parse("2026-12-01T00:30:00+08:00", CultureInfo.InvariantCulture));
        var snapshot = await WeatherAggregator.FetchAsync(city, settings, WeatherSettings.AutoSource, CancellationToken.None, null, fixtureClock);
        Clear();
        var (part, sources) = await WeatherAggregator.FetchPartAsync(city, settings, WeatherSettings.AutoSource,
            [WeatherDomain.Current, WeatherDomain.Warning, WeatherDomain.Minutely], CancellationToken.None);
        check("Auto in China: full and background fetches combine Xiaomi + China Weather grid under |auto with minimal requests",
            snapshot.Temperature == 21.1 && snapshot.Sources.GetValueOrDefault("Daily") == "小米天气"
            && snapshot.Sources.GetValueOrDefault("Current") == "中国天气网 + 小米天气" && snapshot.Air?.Aqi == 78
            && snapshot.CityKey.EndsWith("|auto", StringComparison.Ordinal) && snapshot.Summary is not null
            && part?.Current?.Temperature == 21.1 && part.Warnings is { Count: 0 } && part.Minutes is { Count: 24 }
            && sources.GetValueOrDefault("Current") == "中国天气网 + 小米天气" && alls == 2 && hourlies == 1 && grids == 2);

        var firstHour = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.FromHours(8));
        var allOnly = XiaomiSource.Parse(Fixture("xiaomi-all-dalang.json"), null, null, chinese: true)!;
        var withHourly = XiaomiSource.Parse(Fixture("xiaomi-all-dalang.json"), Fixture("xiaomi-hourly-dalang.json"), null, chinese: true)!;
        check("The combined response keeps its own next hours, and the hourly endpoint's hours replace them",
            allOnly.Hours is { Count: > 0 } bundledHours && bundledHours[0].Time == "2026-12-01T01:00" && bundledHours.All(hour => hour.Temperature is not null)
            && withHourly.Hours is { Count: > 0 } endpointHours && XiaomiSource.Parse(null, Fixture("xiaomi-hourly-dalang.json"), null, chinese: true)!.Hours is { } alone
            && endpointHours.Select(hour => (hour.Time, hour.Temperature, hour.WindKmh)).SequenceEqual(alone.Select(hour => (hour.Time, hour.Temperature, hour.WindKmh))));
        check("The combined response caches the city's hourly temperature without a separate hourly request",
            XiaomiSource.CachedHour(city, firstHour.AddMinutes(59)) is { Temperature: 20, Code: 0 }
            && XiaomiSource.CachedHour(city, firstHour.AddHours(23)) is null
            && XiaomiSource.CachedHour(city with { Latitude = 24 }, firstHour) is null
            && hourlies == 1);

        Clear();
        WeatherCnGrid.Get = (_, _) => Task.FromResult(new HttpResult(null, 500));
        var noGrid = await WeatherAggregator.FetchAsync(city, settings, WeatherSettings.AutoSource, CancellationToken.None, null, fixtureClock);
        Clear();
        broken = true;
        int before = fake.Calls;
        var fallback = await WeatherAggregator.FetchAsync(city, settings, WeatherSettings.AutoSource, CancellationToken.None, null, fixtureClock);
        int tried = alls;
        broken = false;
        var paused = await WeatherAggregator.FetchAsync(city, settings, WeatherSettings.AutoSource, CancellationToken.None, null, fixtureClock);
        var elsewhere = new City("大朗镇 · 东莞市 · 广东省 · 中国", 22.95, 113.95, "101281601") { CountryCode = "CN" };
        broken = true;
        Clear();
        var (bgPart, bgSources) = await WeatherAggregator.FetchPartAsync(elsewhere, settings, WeatherSettings.AutoSource, [WeatherDomain.Current], CancellationToken.None);
        var chosen = await WeatherAggregator.FetchAsync(new City("Seattle", 47.61, -122.33) { CountryCode = "US" }, settings, "openmeteo", CancellationToken.None, null, fixtureClock);
        check("Xiaomi degradation: grid failure uses Xiaomi current; Xiaomi failure pauses and falls back to Open-Meteo for full and background reads",
            noGrid.Temperature == 19 && noGrid.Sources.GetValueOrDefault("Current") == "小米天气"
            && fallback.Temperature == 15 && fallback.Sources.GetValueOrDefault("Current") == "Open-Meteo" && WeatherRoute.Paused(city) && fake.Calls > before
            && paused.Sources.GetValueOrDefault("Current") == "Open-Meteo" && alls == tried
            && bgPart?.Current?.Temperature == 15 && bgSources.GetValueOrDefault("Current") == "Open-Meteo" && WeatherRoute.Paused(elsewhere)
            && chosen.Sources.GetValueOrDefault("Current") == "Open-Meteo" && chosen.CityKey.EndsWith("|openmeteo", StringComparison.Ordinal));

        // Hourly-only failure mixes Open-Meteo hours with Xiaomi without pausing Xiaomi.
        Clear();
        broken = false;
        WeatherCnGrid.Get = (_, _) => Task.FromResult(new HttpResult(Fixture("weathercn-sk-dalang.json"), 200));
        var hourlyBroken = XiaomiSource.Get;
        XiaomiSource.Get = (url, token) => url.Contains("/weather/forecast/hourly?", StringComparison.Ordinal) ? Task.FromResult(new HttpResult(null, 500)) : hourlyBroken(url, token);
        var mixed = new City("大朗镇 · 东莞市 · 广东省 · 中国", 22.97, 113.97, "101281601") { CountryCode = "CN" };
        int hourCalls = fake.HourCalls;
        var noHours = await WeatherAggregator.FetchAsync(mixed, settings, WeatherSettings.AutoSource, CancellationToken.None, null, fixtureClock);
        XiaomiSource.Get = hourlyBroken;
        check("Xiaomi hourly-only failure: fills hours from Open-Meteo while keeping Xiaomi daily/current without pausing",
            noHours.Sources.GetValueOrDefault("Hourly")?.StartsWith("Open-Meteo", StringComparison.Ordinal) == true && fake.HourCalls > hourCalls
            && noHours.Sources.GetValueOrDefault("Daily") == "小米天气" && noHours.Temperature == 21.1 && !WeatherRoute.Paused(mixed));
    }

    private static async Task AheadAndPrecision(Action<string, bool> check)
    {
        Clear();
        var clock = DateTimeOffset.Parse("2026-12-01T09:00:00+08:00", CultureInfo.InvariantCulture);
        WeatherCache.Clock = () => clock;
        int fetches = 0;
        Task<string?> Fetch(CancellationToken _) { fetches++; return Task.FromResult<string?>("body " + fetches); }
        var life = TimeSpan.FromMinutes(15);
        clock = clock.AddSeconds(30);
        await WeatherCache.GetAsync<string>("test", "ahead", life, Fetch, CancellationToken.None);
        clock = clock.AddMinutes(14).AddSeconds(30);
        var plain = await WeatherCache.GetAsync<string>("test", "ahead", life, Fetch, CancellationToken.None);
        string? renewed, kept;
        using (WeatherCache.Ahead(WeatherPlan.Ahead))
        {
            renewed = await WeatherCache.GetAsync<string>("test", "ahead", life, Fetch, CancellationToken.None);
            clock = clock.AddMinutes(5);
            kept = await WeatherCache.GetAsync<string>("test", "ahead", life, Fetch, CancellationToken.None);
        }
        WeatherCache.Clock = () => DateTimeOffset.Now;

        Clear();
        string? asked = null;
        OpenMeteoMinutes.Get = (url, _) => { asked = url; return Task.FromResult(new HttpResult(null, 400)); };
        await OpenMeteoMinutes.FetchAsync(new City("当前位置", 47.606209123, -122.332071456), () => DateTimeOffset.Now, CancellationToken.None);
        check("Cache Ahead margin renews near-expiry entries while keeping fresh ones; Open-Meteo rounds coordinates to 4 decimals",
            plain == "body 1" && renewed == "body 2" && kept == "body 2" && fetches == 2
            && asked?.Contains("latitude=47.6062&longitude=-122.3321&", StringComparison.Ordinal) == true);
    }
}
