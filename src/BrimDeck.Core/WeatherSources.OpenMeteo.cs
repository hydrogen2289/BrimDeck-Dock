using System.Globalization;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Core;

public sealed class OpenMeteoSource : IWeatherSource
{
    public WeatherSourceInfo Info { get; } = new("openmeteo", "Open-Meteo",
        [WeatherDomain.Current, WeatherDomain.Hourly, WeatherDomain.Daily, WeatherDomain.Air, WeatherDomain.History, WeatherDomain.Minutely]);
    public bool CanServe(City city, WeatherSettings settings) => true;

    public async Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
    {
        bool Want(WeatherDomain domain) => need.Contains(domain);
        // 一份 forecast 响应同时覆盖实况、每日（含天文）与过去 10 天，三者共用一次请求。
        bool wantForecast = Want(WeatherDomain.Current) || Want(WeatherDomain.Daily) || Want(WeatherDomain.History);
        // 坐标取 4 位小数（约 10 米），与其他服务相同：Windows 定位给出的完整坐标不原样发出。
        string location = FormattableString.Invariant($"latitude={city.Latitude:0.####}&longitude={city.Longitude:0.####}&timezone=auto");
        string site = FormattableString.Invariant($"{city.Latitude:0.00},{city.Longitude:0.00}");
        bool onlyCurrent = need.Count == 1 && Want(WeatherDomain.Current);
        var forecast = onlyCurrent
            ? FetchParsed("v2|current|" + site, TimeSpan.FromMinutes(15),
                $"https://api.open-meteo.com/v1/forecast?{location}&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m,rain,showers,snowfall,is_day&timeformat=unixtime",
                ParseForecast, "current", token, allowStale: false)
            : wantForecast
                ? FetchParsed("v2|forecast|" + site, TimeSpan.FromMinutes(15),
                    $"https://api.open-meteo.com/v1/forecast?{location}&current=temperature_2m,apparent_temperature,relative_humidity_2m,dew_point_2m,precipitation,rain,showers,snowfall,weather_code,pressure_msl,cloud_cover,wind_speed_10m,wind_direction_10m,wind_gusts_10m,visibility,is_day&daily=weather_code,temperature_2m_max,temperature_2m_min,temperature_2m_mean,apparent_temperature_max,apparent_temperature_min,sunrise,sunset,moonrise,moonset,uv_index_max,precipitation_sum,precipitation_probability_max,wind_speed_10m_max,wind_gusts_10m_max,wind_direction_10m_dominant,relative_humidity_2m_mean,pressure_msl_mean,cloud_cover_mean&past_days=10&forecast_days=14",
                    ParseForecast, "forecast", token)
                : Task.FromResult<WeatherPart?>(null);
        var hourly = Want(WeatherDomain.Hourly)
            ? FetchParsed("v2|hourly|" + site, TimeSpan.FromMinutes(30),
                $"https://api.open-meteo.com/v1/forecast?{location}&hourly=temperature_2m,apparent_temperature,relative_humidity_2m,dew_point_2m,precipitation,precipitation_probability,weather_code,pressure_msl,cloud_cover,visibility,wind_speed_10m,wind_direction_10m,wind_gusts_10m,uv_index&past_days=1&forecast_days=4",
                ParseHourly, "hourly", token)
            : Task.FromResult<WeatherPart?>(null);
        var air = Want(WeatherDomain.Air)
            ? FetchParsed("v2|air|" + site, TimeSpan.FromMinutes(30),
                $"https://air-quality-api.open-meteo.com/v1/air-quality?{location}&current=pm2_5,pm10,us_aqi",
                ParseAir, "air", token)
            : Task.FromResult<WeatherPart?>(null);
        // 分钟降水只取区域模型的真实数据，没有的地点不给（见 OpenMeteoMinutes）。
        var minute = Want(WeatherDomain.Minutely) ? OpenMeteoMinutes.FetchAsync(city, () => DateTimeOffset.Now, token) : Task.FromResult<List<MinutePoint>?>(null);
        await Task.WhenAll(forecast, hourly, air, minute).ConfigureAwait(false);
        var part = new WeatherPart();
        if (forecast.Result is { } fc)
        {
            part.TimeZone = fc.TimeZone;
            part.Current = fc.Current?.Copy();
            part.Days = fc.Days;
        }
        if (onlyCurrent) return part.Current is null ? null : part;
        if (hourly.Result?.Hours is { Count: > 0 } hours)
        {
            part.Hours = hours;
            // 当前 UV 从小时序列补齐：current 接口不返回 uv_index。
            if (part.Current is { Uv: null })
            {
                string? zone = !string.IsNullOrWhiteSpace(city.TimeZoneId) ? city.TimeZoneId : part.TimeZone;
                var now = DateTimeOffset.UtcNow.ToOffset(WeatherClock.Offset(zone, city, DateTimeOffset.UtcNow));
                string nowKey = now.ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture);
                string nextKey = now.AddHours(1).ToString("yyyy-MM-ddTHH:00", CultureInfo.InvariantCulture);
                var pick = hours.FirstOrDefault(hour => hour.Time == nowKey && hour.Uv is not null)
                    ?? hours.FirstOrDefault(hour => hour.Uv is not null
                        && string.CompareOrdinal(hour.Time, nowKey) >= 0 && string.CompareOrdinal(hour.Time, nextKey) <= 0);
                if (pick is { Uv: { } uv }) part.Current.Uv = uv;
            }
        }
        part.Air = air.Result?.Air;
        part.Minutes = minute.Result;
        return part.Current is null && part.Days is null && part.Hours is null && part.Air is null
            && part.Minutes is not { Count: > 0 } ? null : part;
    }

    // 一次解析并按结构化对象缓存：避免取回后校验解析一次、组装再解析一次，也不再把大段原始 JSON 转义存进外层字符串。
    private static Task<WeatherPart?> FetchParsed(string key, TimeSpan ttl, string url, Func<JsonElement, WeatherPart?> parse, string kind, CancellationToken token, bool allowStale = true)
        => WeatherCache.GetAsync<WeatherPart>("openmeteo", key, ttl, async ct =>
        {
            var body = (await WeatherHttp.GetAsync("openmeteo", url, ct).ConfigureAwait(false)).Body;
            if (body is null) return null;
            try
            {
                using var json = JsonDocument.Parse(body);
                return Usable(kind, json.RootElement) ? parse(json.RootElement) : null;
            }
            catch (JsonException) { return null; }
        }, token, allowStale);

    private static WeatherPart? ParseForecast(JsonElement root)
    {
        var part = new WeatherPart { TimeZone = Json.Text(root, "timezone") };
        if (Json.Get(root, "current") is { } current)
        {
            double liquid = (Json.Number(current, "rain") ?? 0) + (Json.Number(current, "showers") ?? 0);
            double snow = Json.Number(current, "snowfall") ?? 0;
            part.Current = new CurrentPart
            {
                ObservedAt = Json.Get(current, "time") is { ValueKind: JsonValueKind.Number } time && time.TryGetInt64(out long unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix)
                    : DateTime.TryParse(Json.Text(current, "time"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
                        ? new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromSeconds(Json.Integer(root, "utc_offset_seconds") ?? 0)) : null,
                Temperature = Json.Number(current, "temperature_2m"), FeelsLike = Json.Number(current, "apparent_temperature"),
                Humidity = Json.Integer(current, "relative_humidity_2m"), DewPointC = Json.Number(current, "dew_point_2m"),
                PrecipMm = Json.Number(current, "precipitation"),
                PrecipType = snow > 0 && liquid > 0 ? "mixed" : snow > 0 ? "snow" : liquid > 0 ? "rain" : null,
                Code = Json.Integer(current, "weather_code"),
                PressureHpa = Json.Number(current, "pressure_msl"), CloudPercent = Json.Number(current, "cloud_cover"),
                WindKmh = Json.Number(current, "wind_speed_10m"), WindDirDeg = Json.Number(current, "wind_direction_10m"),
                WindGustKmh = Json.Number(current, "wind_gusts_10m"), VisibilityKm = Json.Number(current, "visibility") is { } visibility ? visibility / 1000 : null,
                IsDay = Json.Integer(current, "is_day") is { } day ? day != 0 : null
            };
        }
        if (Json.Get(root, "daily") is { } daily && Json.Get(daily, "time") is { } dates)
        {
            int count = dates.GetArrayLength();
            string[] names = ["weather_code", "temperature_2m_max", "temperature_2m_min", "temperature_2m_mean", "apparent_temperature_max", "apparent_temperature_min", "sunrise", "sunset", "moonrise", "moonset", "uv_index_max", "precipitation_sum", "precipitation_probability_max", "wind_speed_10m_max", "wind_gusts_10m_max", "wind_direction_10m_dominant", "relative_humidity_2m_mean", "pressure_msl_mean", "cloud_cover_mean"];
            var arrays = names.ToDictionary(name => name, name => Json.Get(daily, name));
            double? At(string name, int index) => arrays[name] is { } array && index < array.GetArrayLength() && array[index].ValueKind == JsonValueKind.Number ? array[index].GetDouble() : null;
            string? TextAt(string name, int index) => arrays[name] is { } array && index < array.GetArrayLength() && array[index].ValueKind == JsonValueKind.String ? array[index].GetString() : null;
            string? DateAt(int index) => index < count && dates[index].ValueKind == JsonValueKind.String ? dates[index].GetString() : null;
            part.Days = [];
            for (int i = 0; i < count; i++)
            {
                string? date = DateAt(i); if (date is null) continue;
                part.Days.Add(new DayPoint
                {
                    Date = date[..10], Code = (int?)(At("weather_code", i)), HighC = At("temperature_2m_max", i), LowC = At("temperature_2m_min", i),
                    AvgTempC = At("temperature_2m_mean", i),
                    FeelsHighC = At("apparent_temperature_max", i), FeelsLowC = At("apparent_temperature_min", i),
                    Sunrise = TextAt("sunrise", i), Sunset = TextAt("sunset", i),
                    Moonrise = TextAt("moonrise", i), Moonset = TextAt("moonset", i), UvMax = At("uv_index_max", i),
                    PrecipMm = At("precipitation_sum", i), RainProb = (int?)At("precipitation_probability_max", i),
                    WindMaxKmh = At("wind_speed_10m_max", i), GustMaxKmh = At("wind_gusts_10m_max", i),
                    WindDirDeg = At("wind_direction_10m_dominant", i), Humidity = (int?)At("relative_humidity_2m_mean", i),
                    PressureHpa = At("pressure_msl_mean", i), CloudPercent = At("cloud_cover_mean", i)
                });
            }
        }
        return part.Current is null && part.Days is null ? null : part;
    }

    private static WeatherPart? ParseHourly(JsonElement root)
    {
        if (Json.Get(root, "hourly") is not { } h || Json.Get(h, "time") is not { } times) return null;
        int count = times.GetArrayLength();
        string[] names = ["temperature_2m", "apparent_temperature", "relative_humidity_2m", "dew_point_2m", "precipitation", "precipitation_probability", "weather_code", "pressure_msl", "cloud_cover", "visibility", "wind_speed_10m", "wind_direction_10m", "wind_gusts_10m", "uv_index"];
        var arrays = names.ToDictionary(name => name, name => Json.Get(h, name));
        double? At(string name, int index) => arrays[name] is { } array && index < array.GetArrayLength() && array[index].ValueKind == JsonValueKind.Number ? array[index].GetDouble() : null;
        string? TextAt(int index) => index < count && times[index].ValueKind == JsonValueKind.String ? times[index].GetString() : null;
        var hours = new List<HourPoint>(count);
        for (int i = 0; i < count; i++)
        {
            string? time = TextAt(i); if (time is null) continue;
            hours.Add(new HourPoint
            {
                Time = time, Temperature = At("temperature_2m", i), FeelsLike = At("apparent_temperature", i),
                Humidity = (int?)At("relative_humidity_2m", i), DewPointC = At("dew_point_2m", i), PrecipMm = At("precipitation", i),
                RainProb = (int?)At("precipitation_probability", i), Code = (int?)At("weather_code", i), PressureHpa = At("pressure_msl", i),
                CloudPercent = At("cloud_cover", i), VisibilityKm = At("visibility", i) is { } visibility ? visibility / 1000 : null,
                WindKmh = At("wind_speed_10m", i), WindDirDeg = At("wind_direction_10m", i), WindGustKmh = At("wind_gusts_10m", i), Uv = At("uv_index", i)
            });
        }
        return hours.Count > 0 ? new WeatherPart { Hours = hours } : null;
    }

    private static WeatherPart? ParseAir(JsonElement root)
    {
        if (Json.Get(root, "current") is not { } current
            || (Json.Integer(current, "us_aqi") is null && Json.Integer(current, "pm2_5") is null && Json.Integer(current, "pm10") is null)) return null;
        int? aqi = Json.Integer(current, "us_aqi");
        double? pm25Val = Json.Number(current, "pm2_5");
        double? pm10Val = Json.Number(current, "pm10");
        var air = new AirPart
        {
            Aqi = aqi,
            Pm25 = pm25Val is { } p25 ? (int)Math.Round(p25) : null,
            Pm10 = pm10Val is { } p10 ? (int)Math.Round(p10) : null,
            Standard = "us_aqi",
            Level = aqi is { } v ? WeatherCodes.AqiBand(v) : null,
            Text = aqi is { } t ? WeatherCodes.UsAqiText(t) : null
        };
        if (pm25Val is { } v25) air.Pollutants["pm2p5"] = v25;
        if (pm10Val is { } v10) air.Pollutants["pm10"] = v10;
        return new WeatherPart { Air = air };
    }

    // 按缓存键对应的请求类型检查必需数据段：失败时 fetch 返回 null，WeatherCache 保留旧缓存（或按 allowStale 返回空）。
    private static bool Usable(string kind, JsonElement root)
    {
        static bool Array(JsonElement? parent, string name, out JsonElement array)
        {
            array = default;
            if (parent is not { } value || Json.Get(value, name) is not { } found || found.ValueKind != JsonValueKind.Array) return false;
            array = found; return true;
        }
        switch (kind)
        {
            case "current":
                return Json.Get(root, "current") is { } current && Json.Number(current, "temperature_2m") is not null;
            case "forecast":
                return Json.Get(root, "current") is { } now && Json.Number(now, "temperature_2m") is not null
                    && Array(Json.Get(root, "daily"), "time", out var dates) && dates.GetArrayLength() > 0;
            case "hourly":
                if (!Array(Json.Get(root, "hourly"), "time", out var times) || times.GetArrayLength() == 0) return false;
                if (!Array(Json.Get(root, "hourly"), "temperature_2m", out var temperatures)) return false;
                return temperatures.GetArrayLength() == times.GetArrayLength();
            case "air":
                return Json.Get(root, "current") is { } air
                    && (Json.Integer(air, "pm2_5") is not null || Json.Integer(air, "pm10") is not null || Json.Integer(air, "us_aqi") is not null);
            default:
                return true;
        }
    }
}
