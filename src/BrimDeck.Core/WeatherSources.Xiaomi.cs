using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BrimDeck.Core;

// 小米天气（weatherapi.market.xiaomi.com/wtr-v3）：中国的地点（编号以 weathercn: 开头）用它，不需要密钥。
// 不是公开的接口，频率限制没有说明，可能变化或失效；连不上或返回错误时这个地点改用 Open-Meteo（WeatherRoute）。
// 一次 weather/all 取得实况、15 天逐日、分钟降水、预警、空气质量和昨天；逐小时另用 weather/forecast/hourly，
// 它比 weather/all 的逐小时多出降水概率和一句话摘要（desc）。2026-12-01 实测（东莞、中江各一次）：
// - 温度为 ℃；风速为 km/h、风向为角度（实况、逐小时、逐日的 unit 字段都写明）；气压 hPa；能见度可能为空串。
// - 逐日 temperature 每项 from 为最高、to 为最低；weather、wind 的 from 为白天、to 为夜间；第一项是今天
//   （sunRiseSet 第一项的日期与 pubTime 相同）。温度与天气 14 项，降水概率与 AQI 15 项。
// - 逐小时 23 项，从 pubTime（下一个整点）起每小时一项，wind.value 每项带 datetime。
// - 天气代码与中国天气网相同（0 晴、1 多云……53～56 霾），见 CodeOf。
// - 预警：title、type、level（“橙色”）、detail、pubTime、defense[].defenseText，没有发布单位与结束时间。
// - 分钟降水：minutely.precipitation.value 120 个值，从 pubTime 起每分钟一个。单位没有写明，未实测：取样时没有降水，
//   全是 0（2026-12-01 凌晨用 Open-Meteo 查了 30 个大陆城市，都没有在下雨的）。暂记为每分钟的降水量（毫米）。单位只影响
//   降水条的高度；有没有降水、何时开始和停止（降雨提醒按它）只看数值是否大于 0，与单位无关。
// “现在”一栏的温度、湿度、风和天气用中国天气网按经纬度的格点实况（WeatherCnGrid），取不到时用小米的实况；
// 用格点温度时，小米的体感按两个温度的差值平移（见 Current）。
public sealed class XiaomiSource : IWeatherSource
{
    public const string Id = "xiaomi";
    private const string Host = "https://weatherapi.market.xiaomi.com/wtr-v3/";
    // 小米客户端的固定参数：不是密钥，与请求的人无关。
    private const string Fixed = "appKey=weather20151024&sign=zUFJoAR2ZVrDy1vF3D07&isGlobal=false&locale=zh_cn";
    private static readonly WeatherDomain[] Domains =
        [WeatherDomain.Current, WeatherDomain.Hourly, WeatherDomain.Daily, WeatherDomain.Minutely, WeatherDomain.Warning, WeatherDomain.Air, WeatherDomain.History];
    public static string Name => Loc.T("小米天气", "Xiaomi Weather");
    public WeatherSourceInfo Info => new(Id, Name, Domains);
    public bool CanServe(City city, WeatherSettings settings) => true;

    // 仅供测试替换：发出请求并返回正文与状态。
    internal static Func<string, CancellationToken, Task<HttpResult>> Get = (url, token) => WeatherHttp.GetAsync(Id, url, token);
    // 仅供测试替换地址（模拟接口地址写错）。
    internal static string Base = Host;

    internal static readonly TimeSpan MaxHourlyFallbackTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan FallbackHeadroom = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan MinHourlyFallbackBudget = TimeSpan.FromMilliseconds(200);

    // Computes the independent timeout for supplemental Open-Meteo hourly fetch so it always finishes
    // with headroom inside the aggregator's source timeout and never discards already-fetched Xiaomi data.
    internal static TimeSpan ComputeHourlyFallbackBudget(TimeSpan sourceTimeout, TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var remaining = sourceTimeout - elapsed - FallbackHeadroom;
        if (remaining < MinHourlyFallbackBudget) return TimeSpan.Zero;
        return remaining < MaxHourlyFallbackTimeout ? remaining : MaxHourlyFallbackTimeout;
    }

    internal static async Task<WeatherPart?> TrySupplementHourlyAsync(
        Func<CancellationToken, Task<WeatherPart?>> fetchSupplement,
        TimeSpan sourceTimeout,
        TimeSpan elapsed,
        CancellationToken token)
    {
        var budget = ComputeHourlyFallbackBudget(sourceTimeout, elapsed);
        if (budget <= TimeSpan.Zero) return null;
        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        fallbackCts.CancelAfter(budget);
        try { return await fetchSupplement(fallbackCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    public async Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
    {
        long startedAt = Environment.TickCount64;
        if (await WeatherRoute.KeyAsync(city, token).ConfigureAwait(false) is not { } key || !WeatherRoute.InChina(key)) return null;
        string location = FormattableString.Invariant($"latitude={city.Latitude:0.####}&longitude={city.Longitude:0.####}&locationKey={key}");
        bool chinese = !Loc.IsEnglish;
        string site = key + "|" + WeatherRoute.Site(city) + "|" + (chinese ? "zh" : "en");
        bool wantAll = need.Any(domain => domain is not WeatherDomain.Hourly);
        // 失败时不用旧的副本：小米连不上时这个地点改用 Open-Meteo，比显示旧数据好。直接缓存解析后的结构化数据，避免二次解析。
        var all = wantAll ? FetchPart("v2|all|" + site, TimeSpan.FromMinutes(10), $"{Base}weather/all?{location}&days=15&{Fixed}", "all", chinese, token, city) : Task.FromResult<WeatherPart?>(null);
        var hourly = need.Contains(WeatherDomain.Hourly) ? FetchPart("v2|hourly|" + site, TimeSpan.FromMinutes(30), $"{Base}weather/forecast/hourly?{location}&{Fixed}", "hourly", chinese, token) : Task.FromResult<WeatherPart?>(null);
        var grid = need.Contains(WeatherDomain.Current) ? WeatherCnGrid.FetchAsync(city, token) : Task.FromResult<CurrentPart?>(null);
        await Task.WhenAll(all, hourly, grid).ConfigureAwait(false);
        if (wantAll && all.Result is null) return null;
        var part = Combine(all.Result, hourly.Result, grid.Result);
        // 逐小时接口失败而其余取到时，优先在剩余来源预算内由 Open-Meteo 补齐；超时或预算不足时降级使用 weather/all 内嵌的未来 23 小时预报。
        if (need.Contains(WeatherDomain.Hourly) && part?.Hours is not { Count: > 0 })
        {
            if (WeatherSources.Find(WeatherRoute.OpenMeteo) is { } openMeteo)
            {
                var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - startedAt));
                var other = await TrySupplementHourlyAsync(
                    ct => openMeteo.FetchAsync(city, settings, [WeatherDomain.Hourly], ct),
                    WeatherAggregator.SourceTimeout, elapsed, token).ConfigureAwait(false);
                if (other?.Hours is { Count: > 0 } hours)
                {
                    part ??= new WeatherPart { TimeZone = other.TimeZone };
                    part.Hours = hours;
                    part.Credits ??= [];
                    part.Credits[WeatherDomain.Hourly] = openMeteo.Info.Name;
                }
            }
            if (part is not null && part.Hours is not { Count: > 0 } && all.Result?.Hours is { Count: > 0 } bundled)
                part.Hours = bundled;
        }
        return part;
    }

    private static Task<WeatherPart?> FetchPart(string key, TimeSpan life, string url, string kind, bool chinese, CancellationToken token, City? city = null)
        => WeatherCache.GetAsync<WeatherPart>(Id, key, life, async ct =>
        {
            var result = await Get(url, ct).ConfigureAwait(false);
            if (result.Body is not { } body || !Usable(kind, body)) return null;
            return kind == "all" ? Parse(body, null, null, chinese, city) : Parse(null, body, null, chinese);
        }, token, allowStale: false);

    private static WeatherPart? Combine(WeatherPart? all, WeatherPart? hourly, CurrentPart? grid)
    {
        if (all is null && hourly is null) return null;
        var part = new WeatherPart { TimeZone = "Asia/Shanghai" };
        if (all is not null)
        {
            part.Current = MergeGrid(all.Current?.Copy(), grid);
            if (grid is not null && part.Current is not null)
                part.Credits = new() { [WeatherDomain.Current] = WeatherCnGrid.Name + " + " + Name };
            part.Days = all.Days;
            part.Air = all.Air;
            part.Warnings = all.Warnings;
            part.Minutes = all.Minutes;
            part.MinuteSummary = all.MinuteSummary;
        }
        if (hourly is not null)
        {
            part.Hours = hourly.Hours;
            part.Summary = hourly.Summary;
        }
        return part.Current is null && part.Days is null && part.Hours is null ? null : part;
    }

    // 返回 200 但内容不对（出错时的说明、截断的正文）不算取到。
    internal static bool Usable(string kind, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return kind == "all"
                ? Json.Get(root, "current") is { ValueKind: JsonValueKind.Object } current && Json.Get(current, "temperature") is { ValueKind: JsonValueKind.Object }
                    && Json.Get(root, "forecastDaily") is { ValueKind: JsonValueKind.Object }
                : Json.Get(root, "temperature") is { } temperature && Json.Get(temperature, "value") is { ValueKind: JsonValueKind.Array } values && values.GetArrayLength() > 0;
        }
        catch (JsonException) { return false; }
    }

    // 两份正文合成一份数据；grid 是中国天气网的格点实况（没有时为 null）。chinese：界面为中文，来源的中文句子才用。
    internal static WeatherPart? Parse(string? all, string? hourly, CurrentPart? grid, bool chinese, City? city = null)
    {
        var part = new WeatherPart { TimeZone = "Asia/Shanghai" };
        try
        {
            if (all is not null)
            {
                using var doc = JsonDocument.Parse(all);
                var root = doc.RootElement;
                part.Current = Current(root, grid);
                // The combined response includes the next 23 hours even when the separate hourly endpoint was not requested (fewer
                // fields than that endpoint gives). They are kept with this part: Combine takes the hours from the hourly endpoint, and
                // FetchAsync falls back to these when that endpoint and Open-Meteo both fail. They are also recorded for CachedHour.
                if (Json.Get(root, "forecastHourly") is { } bundled && Hours(bundled, compact: true) is { Count: > 0 } forecast)
                {
                    var known = forecast.Where(hour => hour.Temperature is { } t && double.IsFinite(t)).ToList();
                    if (city is not null) WeatherHourHistory.Record(CompactForecastKey(city), known, forecast[0].Time);
                    if (known.Count > 0) part.Hours = known;
                }
                if (grid is not null && part.Current is not null)
                    part.Credits = new() { [WeatherDomain.Current] = WeatherCnGrid.Name + " + " + Name };
                part.Days = Days(root);
                part.Air = Air(root);
                part.Warnings = Warnings(root);
                (part.Minutes, string? words) = Minutes(root);
                if (chinese && part.Minutes is not null) part.MinuteSummary = words;
            }
            if (hourly is not null)
            {
                using var doc = JsonDocument.Parse(hourly);
                part.Hours = Hours(doc.RootElement);
                if (chinese && Json.Text(doc.RootElement, "desc") is { Length: > 0 } desc) part.Summary = desc.Trim();
            }
        }
        catch (JsonException) { return null; }
        return part.Current is null && part.Days is null && part.Hours is null ? null : part;
    }

    // 天气代码（与中国天气网相同）→ 本项目使用的 WMO 代码。代码的含义是中国天气网的天气现象代码表（0 晴、1 多云、2 阴……）；
    // 中国天气网的 sk 接口同时返回代码与名称，实测 n00 为“晴”，小米的实况代码同一时刻为 0。没有列出的代码（例如 99 无）为 null，不猜。
    public static int? CodeOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = text.Trim();
        if (value.Length > 0 && value[0] is 'd' or 'n') value = value[1..];
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code)) return null;
        return code switch
        {
            0 => 0,              // 晴
            1 => 2,              // 多云
            2 => 3,              // 阴
            3 => 80,             // 阵雨
            4 => 95,             // 雷阵雨
            5 => 96,             // 雷阵雨伴有冰雹
            6 => 68,             // 雨夹雪
            7 or 301 => 61,      // 小雨、雨
            8 or 21 => 63,       // 中雨、小到中雨
            9 or 10 or 11 or 12 or 22 or 23 or 24 or 25 => 65,   // 大雨、暴雨、大暴雨、特大暴雨及其间的过渡
            13 => 85,            // 阵雪
            14 or 302 => 71,     // 小雪、雪
            15 or 26 => 73,      // 中雪、小到中雪
            16 or 27 => 75,      // 大雪、中到大雪
            17 or 28 => 38,      // 暴雪、大到暴雪
            18 => 45,            // 雾
            19 => 66,            // 冻雨
            20 => 9,             // 沙尘暴
            29 => 6,             // 浮尘
            30 => 7,             // 扬沙
            31 => 34,            // 强沙尘暴
            32 or 49 or 57 or 58 => 47,   // 浓雾、强浓雾、大雾、特强浓雾
            53 or 54 or 55 or 56 => 5,    // 霾（中度、重度、严重）
            _ => null
        };
    }

    // 实况：小米的 current，有格点实况时温度、湿度、风和天气用格点的。
    private static CurrentPart? Current(JsonElement root, CurrentPart? grid)
    {
        if (Json.Get(root, "current") is not { ValueKind: JsonValueKind.Object } current) return grid?.Copy();
        double? Value(string name) => Json.Get(current, name) is { ValueKind: JsonValueKind.Object } item ? Json.Number(item, "value") : null;
        var wind = Json.Get(current, "wind");
        var part = new CurrentPart
        {
            ObservedAt = Time(Json.Text(current, "pubTime")),
            Temperature = Value("temperature"), FeelsLike = Value("feelsLike"),
            Humidity = Value("humidity") is { } humidity ? (int)Math.Round(humidity) : null,
            PressureHpa = Value("pressure"), VisibilityKm = Value("visibility"), Uv = Json.Number(current, "uvIndex"),
            Code = CodeOf(Json.Text(current, "weather")),
            WindKmh = wind is { } w && Json.Get(w, "speed") is { ValueKind: JsonValueKind.Object } speed ? Json.Number(speed, "value") : null,
            WindDirDeg = wind is { } d && Json.Get(d, "direction") is { ValueKind: JsonValueKind.Object } direction ? Json.Number(direction, "value") : null
        };
        return MergeGrid(part, grid);
    }

    private static CurrentPart? MergeGrid(CurrentPart? part, CurrentPart? grid)
    {
        if (part is null) return grid?.Copy();
        if (grid is null) return part;
        // 温度、湿度、天气与风都取格点的，观测时间也取格点的（格点接口不给时刻，是取到它的时刻），与显示的数值一致。
        part.ObservedAt = grid.ObservedAt ?? part.ObservedAt;
        // 体感跟着温度平移：小米的体感是按它自己的区县温度给的（中江取样：温度 7°、体感 12°），格点温度不同时直接并排会对不上。
        // 体感 = 小米的体感 +（格点温度 − 小米的实况温度），保持小米原来给出的差距。小米缺体感或实况温度时不给体感，不估算。
        if (grid.Temperature is { } gridTemperature)
            part.FeelsLike = part.FeelsLike is { } feels && part.Temperature is { } own ? feels + (gridTemperature - own) : null;
        part.Temperature = grid.Temperature ?? part.Temperature;
        part.Humidity = grid.Humidity ?? part.Humidity;
        if (grid.Code is not null)
        {
            part.Code = grid.Code;
            part.Condition = grid.Condition;
        }
        else if (part.Condition is null && grid.Condition is not null)
        {
            part.Condition = grid.Condition;
        }
        if (grid.IsDay is not null) part.IsDay = grid.IsDay;
        // 风整组取格点的（等级与方向），不与小米的风速混用。
        if (grid.WindScale is not null || grid.WindDir is not null)
        {
            part.WindScale = grid.WindScale; part.WindKmh = grid.WindKmh;
            part.WindDir = grid.WindDir; part.WindDirDeg = grid.WindDirDeg;
        }
        return part;
    }

    // 15 天逐日：第一项是 pubTime 当天；有日出日落的项按它的日期。
    private static List<DayPoint>? Days(JsonElement root)
    {
        if (Json.Get(root, "forecastDaily") is not { ValueKind: JsonValueKind.Object } daily) return null;
        var start = Time(Json.Text(daily, "pubTime"));
        var days = new List<DayPoint>();
        var temperature = Values(daily, "temperature");
        var weather = Values(daily, "weather");
        var sun = Values(daily, "sunRiseSet");
        var rain = Values(daily, "precipitationProbability");
        var aqi = Values(daily, "aqi");
        var windDir = Json.Get(daily, "wind") is { } wind ? Values(wind, "direction") : [];
        var windSpeed = Json.Get(daily, "wind") is { } wind2 ? Values(wind2, "speed") : [];
        int count = new[] { temperature.Count, weather.Count, sun.Count }.Max();
        for (int i = 0; i < count; i++)
        {
            var rise = i < sun.Count ? Time(Json.Text(sun[i], "from")) : null;
            var set = i < sun.Count ? Time(Json.Text(sun[i], "to")) : null;
            DateTime? date = rise?.Date ?? start?.Date.AddDays(i);
            if (date is null) continue;
            var day = new DayPoint { Date = WeatherClock.DateKey(date.Value), Sunrise = Clock(rise), Sunset = Clock(set) };
            if (i < temperature.Count) { day.HighC = Json.Number(temperature[i], "from"); day.LowC = Json.Number(temperature[i], "to"); }
            if (i < weather.Count) { day.Code = CodeOf(Json.Text(weather[i], "from")); day.NightCode = CodeOf(Json.Text(weather[i], "to")); }
            if (i < rain.Count && Number(rain[i]) is { } chance) day.RainProb = (int)Math.Round(chance);
            if (i < aqi.Count && Number(aqi[i]) is { } index) day.Aqi = (int)Math.Round(index);
            if (i < windDir.Count) { day.WindDirDeg = Json.Number(windDir[i], "from"); day.NightWindDirDeg = Json.Number(windDir[i], "to"); }
            if (i < windSpeed.Count) { day.WindMaxKmh = Json.Number(windSpeed[i], "from"); day.NightWindMaxKmh = Json.Number(windSpeed[i], "to"); }
            days.Add(day);
        }
        // 昨天：最高最低、白天与夜间的天气、日出日落（归 History 域）。
        if (Json.Get(root, "yesterday") is { ValueKind: JsonValueKind.Object } yesterday && Time(Json.Text(yesterday, "date")) is { } at
            && (Json.Number(yesterday, "tempMax") is not null || Json.Number(yesterday, "tempMin") is not null))
            days.Insert(0, new DayPoint
            {
                Date = WeatherClock.DateKey(at.Date), HighC = Json.Number(yesterday, "tempMax"), LowC = Json.Number(yesterday, "tempMin"),
                Code = CodeOf(Json.Text(yesterday, "weatherStart")), NightCode = CodeOf(Json.Text(yesterday, "weatherEnd")),
                Sunrise = Clock(Time(Json.Text(yesterday, "sunRise"))), Sunset = Clock(Time(Json.Text(yesterday, "sunSet")))
            });
        return days.Count > 0 ? days : null;
    }

    private static string CompactForecastKey(City city) => "compact/" + WeatherKeys.CacheKey(city, Id);

    public static HourPoint? CachedHour(City city, DateTimeOffset instant)
        => WeatherHourHistory.Find(CompactForecastKey(city), instant.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture));

    // pubTime marks the first hour. The dedicated hourly endpoint also timestamps its wind readings.
    private static List<HourPoint>? Hours(JsonElement root, bool compact = false)
    {
        var temperature = Json.Get(root, "temperature");
        var start = temperature is { } t ? Time(Json.Text(t, "pubTime")) : null;
        var temperatures = Values(root, "temperature");
        var codes = Values(root, "weather");
        var chances = compact ? [] : Values(root, "precipitationProbability");
        var aqi = compact ? [] : Values(root, "aqi");
        var wind = compact ? [] : Values(root, "wind");
        if (start is null || temperatures.Count == 0) return null;
        var hours = new List<HourPoint>();
        for (int i = 0; i < temperatures.Count; i++)
        {
            var at = i < wind.Count && Time(Json.Text(wind[i], "datetime")) is { } stamped ? stamped : start.Value.AddHours(i);
            hours.Add(new HourPoint
            {
                Time = at.ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture),
                Temperature = Number(temperatures[i]),
                Code = i < codes.Count ? CodeOf(codes[i].ToString()) : null,
                RainProb = i < chances.Count && Number(chances[i]) is { } chance ? (int)Math.Round(chance) : null,
                Aqi = i < aqi.Count && Number(aqi[i]) is { } index ? (int)Math.Round(index) : null,
                WindKmh = i < wind.Count ? Json.Number(wind[i], "speed") : null,
                WindDirDeg = i < wind.Count ? Json.Number(wind[i], "direction") : null
            });
        }
        return hours;
    }

    // 空气质量：国标 AQI 与六项浓度（CO 为 mg/m³，其余 μg/m³），来源标为中国环境监测总站。
    private static AirPart? Air(JsonElement root)
    {
        if (Json.Get(root, "aqi") is not { ValueKind: JsonValueKind.Object } aqi || Json.Integer(aqi, "aqi") is not { } index) return null;
        var air = new AirPart
        {
            Aqi = index, Level = WeatherCodes.AqiBand(index), Standard = "cn-mee",
            Pm25 = Json.Integer(aqi, "pm25"), Pm10 = Json.Integer(aqi, "pm10"),
            Primary = Json.Text(aqi, "primary") is { Length: > 0 } primary ? primary : null,
            HealthGeneral = Json.Text(aqi, "suggest") is { Length: > 0 } suggest ? suggest : null
        };
        foreach (var (code, name) in new[] { ("pm2p5", "pm25"), ("pm10", "pm10"), ("o3", "o3"), ("no2", "no2"), ("so2", "so2"), ("co", "co") })
            if (Json.Number(aqi, name) is { } value) air.Pollutants[code] = value;
        return air;
    }

    // 预警：等级的颜色换成和风的写法（blue、yellow、orange、red），防御指引并成一句。空列表是有效的回答（当前没有预警）。
    private static List<WarningItem>? Warnings(JsonElement root)
    {
        if (Json.Get(root, "alerts") is not { ValueKind: JsonValueKind.Array } alerts) return null;
        var result = new List<WarningItem>();
        foreach (var alert in alerts.EnumerateArray())
        {
            string level = (Json.Text(alert, "level") ?? "").Trim();
            var advice = Json.Get(alert, "defense") is { ValueKind: JsonValueKind.Array } defense
                ? defense.EnumerateArray().Select(item => (Json.Text(item, "defenseText") ?? "").Trim().TrimEnd('。', '；')).Where(text => text.Length > 0).ToList() : [];
            result.Add(new WarningItem
            {
                Id = Json.Text(alert, "alertId") ?? "",
                Title = Json.Text(alert, "title") ?? "",
                Type = Json.Text(alert, "type") ?? "",
                Text = Json.Text(alert, "detail") ?? "",
                Level = level switch { "蓝色" => "blue", "黄色" => "yellow", "橙色" => "orange", "红色" => "red", "白色" => "white", "黑色" => "black", _ => level },
                Instruction = advice.Count > 0 ? string.Join("；", advice) + "。" : "",
                IssuedAt = Time(Json.Text(alert, "pubTime"))
            });
        }
        return result;
    }

    // 分钟降水：每 5 分钟并成一点（24 点），数值为这 5 分钟的降水量；status 不为 0 时没有数据。
    private static (List<MinutePoint>? Points, string? Words) Minutes(JsonElement root)
    {
        if (Json.Get(root, "minutely") is not { ValueKind: JsonValueKind.Object } minutely
            || Json.Get(minutely, "precipitation") is not { ValueKind: JsonValueKind.Object } precipitation
            || Json.Integer(precipitation, "status") is not 0 && Json.Integer(precipitation, "status") is not null
            || Time(Json.Text(precipitation, "pubTime")) is not { } stamp
            || Json.Get(precipitation, "value") is not { ValueKind: JsonValueKind.Array } values) return (null, null);
        var start = new DateTimeOffset(stamp.Year, stamp.Month, stamp.Day, stamp.Hour, stamp.Minute, 0, stamp.Offset);
        var list = values.EnumerateArray().Select(Number).ToList();
        var points = new List<MinutePoint>();
        for (int i = 0; i + 5 <= list.Count; i += 5)
        {
            var slice = list.Skip(i).Take(5).ToList();
            points.Add(new MinutePoint
            {
                Time = start.AddMinutes(i).ToString("yyyy-MM-ddTHH:mmzzz", CultureInfo.InvariantCulture),
                Precip = slice.All(value => value is not null) ? slice.Sum(value => value!.Value) : null,
                SpanMinutes = 5
            });
        }
        // “未来两小时不会下雨，您可以放心出门~”：去掉句末的波浪号。
        string? words = Json.Text(precipitation, "description")?.Trim().TrimEnd('~', '～').Trim();
        return points.Any(point => point.Precip is not null) ? (points, string.IsNullOrEmpty(words) ? null : words) : (null, null);
    }

    private static List<JsonElement> Values(JsonElement parent, string name)
        => Json.Get(parent, name) is { ValueKind: JsonValueKind.Object } item && Json.Get(item, "value") is { ValueKind: JsonValueKind.Array } values
            ? [.. values.EnumerateArray()] : [];

    private static double? Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
        _ => null
    };

    private static DateTimeOffset? Time(string? text)
        => !string.IsNullOrWhiteSpace(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

    // 日出日落写成当地时间（yyyy-MM-ddTHH:mm），与其他来源相同。
    private static string? Clock(DateTimeOffset? at) => at?.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
}

// 中国天气网按经纬度的格点实况（forecast.weather.com.cn/town/api/v1/sk）：温度、湿度、风向、风力等级、天气与代码
// （代码前的 d、n 表示白天、夜间）。2026-12-01 实测东莞大朗：{"WS":"0级","WD":"北风","temp":"21.1","weather":"晴",
// "weathercode":"n00","humidity":"82"}。没有体感、气压与观测时间，观测时间记为取到的时刻。不是公开的接口；取不到时
// “现在”一栏用小米的实况。
public static class WeatherCnGrid
{
    public const string Id = "weathercn-grid";
    public static string Name => Loc.T("中国天气网", "China Weather");
    internal static Func<string, CancellationToken, Task<HttpResult>> Get = (url, token) => WeatherHttp.GetAsync(Id, url, token,
        request => request.Headers.Referrer = new Uri("https://m.weather.com.cn/"), 8);
    internal static Func<DateTimeOffset> Clock = () => DateTimeOffset.Now;

    public static Task<CurrentPart?> FetchAsync(City city, CancellationToken token)
    {
        string url = FormattableString.Invariant($"https://forecast.weather.com.cn/town/api/v1/sk?lat={city.Latitude:0.####}&lng={city.Longitude:0.####}");
        // 实况很快过时，取不到时不用旧的。
        return WeatherCache.GetAsync<CurrentPart>(Id, "sk|" + WeatherRoute.Site(city), TimeSpan.FromMinutes(10), async ct =>
        {
            var result = await Get(url, ct).ConfigureAwait(false);
            return result.Body is { } body ? Parse(body, Clock()) : null;
        }, token, allowStale: false);
    }

    internal static CurrentPart? Parse(string body, DateTimeOffset at)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (Json.Number(root, "temp") is not { } temperature) return null;
            string? code = Json.Text(root, "weathercode")?.Trim();
            string? direction = Json.Text(root, "WD")?.Trim();
            string? power = Json.Text(root, "WS")?.Trim();
            int? scale = null;
            if (!string.IsNullOrEmpty(power))
            {
                var numbers = System.Text.RegularExpressions.Regex.Matches(power, "\\d+").Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture)).ToList();
                if (numbers.Count > 0) scale = (int)Math.Round(numbers.Average());
            }
            string? words = Json.Text(root, "weather")?.Trim();
            return new CurrentPart
            {
                ObservedAt = at, Temperature = temperature, Humidity = Json.Integer(root, "humidity"),
                Code = XiaomiSource.CodeOf(code) ?? (words is { Length: > 0 } ? WeatherCodes.FromText(words) : null),
                Condition = string.IsNullOrEmpty(words) ? null : words,
                IsDay = code is { Length: > 0 } && code[0] is 'd' or 'n' ? code[0] == 'd' : null,
                WindScale = scale, WindKmh = scale is { } s ? WeatherCodes.FromWindPower(s.ToString(CultureInfo.InvariantCulture)) : null,
                WindDir = string.IsNullOrEmpty(direction) ? null : direction,
                WindDirDeg = string.IsNullOrEmpty(direction) || double.IsNaN(WeatherCodes.DegreesFromText(direction)) ? null : WeatherCodes.DegreesFromText(direction)
            };
        }
        catch (JsonException) { return null; }
    }
}

// “自动”时每个地点用哪个来源：只看地点本身。小米的地点编号以 weathercn: 开头（中国）用小米天气，其余用 Open-Meteo。
// 港澳台的地点小米返回 accu: 编号（2026-12-01 实测湾仔、台北），所以实际上是中国大陆的地点用小米。
// 编号的来历：地点自带的中国天气网编号（搜索添加的中国城市与定位到的中国地点都有，9 位，以 101 开头）；没有时用小米按坐标
// 查地名的接口查一次（中国返回 weathercn:，海外返回 accu:，2026-12-01 实测东莞、西雅图），按地点记住，跨重启保存。
// 查询失败或查不到时按 Open-Meteo 处理，过一段时间再查。有国家代码且不是中国（含港澳台）的地点不查。
// 小米连不上或返回错误时，这个地点暂停使用小米（Pause），暂停期间用 Open-Meteo，之后再试小米。
public static class WeatherRoute
{
    public const string OpenMeteo = "openmeteo";
    private static readonly TimeSpan FailedRetry = TimeSpan.FromMinutes(30), EmptyRetry = TimeSpan.FromDays(1), PauseFor = TimeSpan.FromMinutes(30);
    private const int Keep = 300;
    internal static Func<DateTimeOffset> Clock = () => DateTimeOffset.Now;
    // 仅供测试替换：按坐标查小米的地点。
    internal static Func<string, CancellationToken, Task<HttpResult>> Get = (url, token) => WeatherHttp.GetAsync(PlaceSearch.XiaomiSource, url, token, null, 8);

    private sealed class Record
    {
        // 小米给的编号（weathercn:… 或 accu:…）；没有查到时为空。
        public string? Key { get; set; }
        public DateTimeOffset? RetryAt { get; set; }
        public DateTimeOffset? PausedUntil { get; set; }
        public DateTimeOffset Seen { get; set; }
    }

    private static readonly object Sync = new();
    private static readonly SemaphoreSlim Lookup = new(1, 1);
    private static Dictionary<string, Record>? _places;
    private static string _loadedFrom = "";
    private static string StorePath => Path.Combine(WeatherFiles.Root, "weather", "place-sources.json");

    public static bool InChina(string? key) => key?.StartsWith("weathercn:", StringComparison.Ordinal) == true;
    // 地点用两位小数（约 1 公里）作键，与天气缓存相同。
    public static string Site(City city) => FormattableString.Invariant($"{city.Latitude:0.00},{city.Longitude:0.00}");

    // 请求的来源：“自动”换成这个地点实际要用的来源，其余原样返回。
    public static async Task<string> SourceAsync(City city, string sourceId, CancellationToken token)
    {
        if (sourceId != WeatherSettings.AutoSource) return sourceId;
        if (Paused(city)) return OpenMeteo;
        return InChina(await KeyAsync(city, token).ConfigureAwait(false)) ? XiaomiSource.Id : OpenMeteo;
    }

    // 地点在小米的编号；不知道（查询失败、没有查到、隔一段时间才再查）时为 null。
    public static async Task<string?> KeyAsync(City city, CancellationToken token)
    {
        if (city.LocationId is { Length: 9 } id && id.StartsWith("101", StringComparison.Ordinal) && id.All(char.IsAsciiDigit)) return "weathercn:" + id;
        if (city.CountryCode is { Length: > 0 } country && country.ToUpperInvariant() is not ("CN" or "HK" or "MO" or "TW")) return null;
        string site = Site(city);
        if (Find(site) is { } known && (known.Key is not null || known.RetryAt > Clock())) return known.Key;
        await Lookup.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Find(site) is { } again && (again.Key is not null || again.RetryAt > Clock())) return again.Key;
            var result = await Get(PlaceSearch.XiaomiReverse(city.Latitude, city.Longitude), token).ConfigureAwait(false);
            string? key = null;
            bool answered = false;
            if (result.Body is { } body)
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        answered = true;
                        key = doc.RootElement.EnumerateArray().Select(item => Json.Text(item, "locationKey") ?? Json.Text(item, "key")).FirstOrDefault(value => !string.IsNullOrEmpty(value));
                    }
                }
                catch (JsonException) { }
            }
            Update(site, record =>
            {
                record.Key = key;
                record.RetryAt = key is not null ? null : Clock() + (answered ? EmptyRetry : FailedRetry);
            });
            return key;
        }
        finally { Lookup.Release(); }
    }

    // 小米连不上或返回错误：这个地点暂时改用 Open-Meteo。
    public static void Pause(City city) => Update(Site(city), record => record.PausedUntil = Clock() + PauseFor);
    public static bool Paused(City city) => Find(Site(city))?.PausedUntil > Clock();

    private static Record? Find(string site)
    {
        lock (Sync)
        {
            Load();
            if (!_places!.TryGetValue(site, out var record)) return null;
            record.Seen = Clock();
            return record;
        }
    }

    private static void Update(string site, Action<Record> change)
    {
        lock (Sync)
        {
            Load();
            if (!_places!.TryGetValue(site, out var record)) _places[site] = record = new Record();
            change(record);
            record.Seen = Clock();
            // 只留最近用过的地点（当前位置随定位变化，会留下许多只用过一次的坐标）。
            foreach (var old in _places.OrderByDescending(pair => pair.Value.Seen).Skip(Keep).Select(pair => pair.Key).ToList()) _places.Remove(old);
            WeatherFiles.WriteAtomic(StorePath, JsonSerializer.Serialize(_places));
        }
    }

    // 仅供测试：丢掉内存里的记录，模拟重启（下次从磁盘读）。
    internal static void Forget() { lock (Sync) _places = null; }
    internal static void ReleaseMemory() { lock (Sync) _places = null; }

    // 记录跟随数据目录（测试会换目录）。
    private static void Load()
    {
        string path = StorePath;
        if (_places is not null && _loadedFrom == path) return;
        _loadedFrom = path;
        try { _places = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, Record>>(File.ReadAllText(path)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _places = null; }
        _places ??= [];
    }
}
