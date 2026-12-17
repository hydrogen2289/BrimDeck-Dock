using System.Globalization;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Core;

// 国内/国外判断、城市名拆分与坐标系换算。
public static class Geo
{
    public static bool IsChina(City city) => city.CountryCode is { Length: > 0 } country
        ? country.Equals("CN", StringComparison.OrdinalIgnoreCase)
        : City.SplitLevels(city.Name).LastOrDefault()?.Trim().ToUpperInvariant() is "中国" or "中國" or "CHINA" or "CN";
    // 城市级名称与省份：都从 City 唯一的完整名称里拆，区县城市取其所属地级市（国内源接口只认城市级）。
    public static (string City, string Province) Parts(City city) => City.GeoPartsOf(city.Name);
    // 中国统一 UTC+8；其他地区按经度估算，仅用于本地日升日落推算的兜底。
    // 中国城市没有 TimeZoneId 时也必须给 +8：按经度算，喀什（87.6°E）会得到 +6，跨日/逐时整点会偏两小时。
    public static double UtcOffsetHours(City city, DateTimeOffset? at = null) => city.TimeZoneId is { Length: > 0 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone.GetUtcOffset(at ?? DateTimeOffset.UtcNow).TotalHours : IsChina(city) ? 8 : (int)Math.Round(city.Longitude / 15.0);

    // ---- 坐标系：程序内只存一套真实坐标（WGS-84）。和风官方词汇表要求中国大陆用 GCJ-02，
    // 换算只发生在和风的请求边界上；GeoAPI 返回的大陆坐标入库前还原成 WGS-84。
    // 是否大陆以数据自带的国家为准（IP 的 country_code、GeoAPI 的 country），不按经纬度猜：
    // 外包框会把首尔、平壤、河内等周边城市算进大陆，近国界的点更是无从分辨。
    private const double GcjA = 6378245.0;
    private const double GcjEe = 0.00669342162296594323;

    // 和风官方词汇表：中国大陆用 GCJ-02，其他地区（含港澳台）用 WGS-84。
    // 国家用数据自带的 country_code / country 判断，港澳台再由 IANA 时区排除，不靠经纬度框猜。
    public static bool InMainland(City city) => IsChina(city)
        && city.TimeZoneId is not ("Asia/Hong_Kong" or "Asia/Macau" or "Asia/Taipei");

    // WGS-84 → GCJ-02（加密，有明确公式）。非大陆原样返回。
    public static (double Lat, double Lon) ToGcj02(City city) => ToGcj02(city.Latitude, city.Longitude, InMainland(city));
    public static (double Lat, double Lon) ToWgs84(City city) => ToWgs84(city.Latitude, city.Longitude, InMainland(city));

    private static (double Lat, double Lon) ToGcj02(double lat, double lon, bool mainland)
    {
        if (!mainland) return (lat, lon);
        double dLat = OffsetLat(lon - 105.0, lat - 35.0), dLon = OffsetLon(lon - 105.0, lat - 35.0);
        double radLat = lat / 180.0 * Math.PI;
        double magic = Math.Sin(radLat);
        magic = 1 - GcjEe * magic * magic;
        double sqrtMagic = Math.Sqrt(magic);
        dLat = dLat * 180.0 / (GcjA * (1 - GcjEe) / (magic * sqrtMagic) * Math.PI);
        dLon = dLon * 180.0 / (GcjA / sqrtMagic * Math.Cos(radLat) * Math.PI);
        return (lat + dLat, lon + dLon);
    }

    // GCJ-02 → WGS-84：迭代反解，5 轮后残差在厘米级，够用于城市尺度。
    private static (double Lat, double Lon) ToWgs84(double lat, double lon, bool mainland)
    {
        if (!mainland) return (lat, lon);
        double guessLat = lat, guessLon = lon;
        for (int i = 0; i < 5; i++)
        {
            var (forwardLat, forwardLon) = ToGcj02(guessLat, guessLon, mainland);
            guessLat += lat - forwardLat;
            guessLon += lon - forwardLon;
        }
        return (guessLat, guessLon);
    }

    // 球面距离（km），用于判断「IP 城市名和系统坐标是不是同一个地方」这类粗判定。
    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double radius = 6371.0;
        double dLat = (lat2 - lat1) * Math.PI / 180.0, dLon = (lon2 - lon1) * Math.PI / 180.0;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                 + Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return radius * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static double OffsetLat(double x, double y)
    {
        double value = -100.0 + 2.0 * x + 3.0 * y + 0.2 * y * y + 0.1 * x * y + 0.2 * Math.Sqrt(Math.Abs(x));
        value += (20.0 * Math.Sin(6.0 * x * Math.PI) + 20.0 * Math.Sin(2.0 * x * Math.PI)) * 2.0 / 3.0;
        value += (20.0 * Math.Sin(y * Math.PI) + 40.0 * Math.Sin(y / 3.0 * Math.PI)) * 2.0 / 3.0;
        value += (160.0 * Math.Sin(y / 12.0 * Math.PI) + 320 * Math.Sin(y * Math.PI / 30.0)) * 2.0 / 3.0;
        return value;
    }

    private static double OffsetLon(double x, double y)
    {
        double value = 300.0 + x + 2.0 * y + 0.1 * x * x + 0.1 * x * y + 0.1 * Math.Sqrt(Math.Abs(x));
        value += (20.0 * Math.Sin(6.0 * x * Math.PI) + 20.0 * Math.Sin(2.0 * x * Math.PI)) * 2.0 / 3.0;
        value += (20.0 * Math.Sin(x * Math.PI) + 40.0 * Math.Sin(x / 3.0 * Math.PI)) * 2.0 / 3.0;
        value += (150.0 * Math.Sin(x / 12.0 * Math.PI) + 300.0 * Math.Sin(x / 30.0 * Math.PI)) * 2.0 / 3.0;
        return value;
    }
}

// 城市时钟与日期轴定位：只有一套实现，数据层、设置页和视图都从这里取“今天”。
public static class WeatherClock
{
    // 公历日期键：来源返回的日期都是 yyyy-MM-dd，键不能跟随线程的区域性（佛历会把 2026 写成 2569）。
    public static string DateKey(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string MonthKey(DateTime date) => date.ToString("yyyyMM", CultureInfo.InvariantCulture);

    // 城市当地在 instant 时刻的 UTC 偏移：优先解析 IANA 时区，拿不到时按经度/中国时区估算。
    public static TimeSpan Offset(string? zone, City city, DateTimeOffset instant)
        => !string.IsNullOrWhiteSpace(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info)
            ? info.GetUtcOffset(instant) : TimeSpan.FromHours(Geo.UtcOffsetHours(city, instant));

    // 城市当地此刻；优先按快照保存的 IANA 时区解析（夏令时随之切换），拿不到时区才退回按经度估算的固定偏移。
    public static DateTimeOffset Now(WeatherSnapshot s)
    {
        if (!string.IsNullOrWhiteSpace(s.TimeZoneId)
            && TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZoneId, out var zone))
            return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        if (s.UtcOffsetMinutes is > -1440 and < 1440)
        {
            try { return DateTimeOffset.Now.ToOffset(TimeSpan.FromMinutes(s.UtcOffsetMinutes)); } catch { }
        }
        return DateTimeOffset.Now;
    }

    // 分钟降水的时间戳 → 绝对时刻。和风 fxTime 自带 +08:00；Open-Meteo time 是城市当地时间、不带偏移，
    // 后者必须按城市偏移解释，否则 DateTimeOffset.TryParse 会用本机时区，跨时区查城市时倒计时会错几个小时。
    public static DateTimeOffset? MinuteAt(WeatherSnapshot s, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        bool explicitOffset = text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');
        if (explicitOffset)
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamped) ? stamped : null;
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        try { return new DateTimeOffset(local, s.TimeZoneId is { Length: > 0 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone.GetUtcOffset(local) : Now(s).Offset); } catch { return null; }
    }

}

// 各来源的天气代码统一成 Open-Meteo 使用的 WMO code，界面图标与配色只认这一套。
public static class WeatherCodes
{
    // 中文天气文本（中国天气网等）→ WMO。取“转”之前的第一种天气作为主天气；无法识别时返回 null，不强行伪装成阴天。
    public static int? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = text.Split('转')[0].Trim();
        if (value.Length == 0 || value is "无" or "未知" or "N/A" or "Unknown") return null;
        if (value.Contains("冰雹", StringComparison.Ordinal)) return 96;
        if (value.Contains("强雷阵雨", StringComparison.Ordinal)) return 97;
        if (value.Contains("雷", StringComparison.Ordinal)) return 95;
        if (value.Contains("冻雨", StringComparison.Ordinal)) return 66;
        if (value.Contains("冻雾", StringComparison.Ordinal) || value.Contains("雾凇", StringComparison.Ordinal)) return 48;
        // 雨夹雪/雨雪是混合降水，必须排在通用「雨」「雪」之前：否则先命中 Contains("雨") 变成普通雨。
        if (value.Contains("雨夹雪", StringComparison.Ordinal) || value.Contains("雨雪", StringComparison.Ordinal)) return 68;
        if (value.Contains("强阵雨", StringComparison.Ordinal)) return 82;
        if (value.Contains("阵雨", StringComparison.Ordinal)) return 80;
        if (value.Contains("暴雨", StringComparison.Ordinal) || value.Contains("大雨", StringComparison.Ordinal)) return 65;
        if (value.Contains("中雨", StringComparison.Ordinal)) return 63;
        if (value.Contains("毛毛雨", StringComparison.Ordinal) || value.Contains("细雨", StringComparison.Ordinal)) return 51;
        if (value.Contains("雨", StringComparison.Ordinal)) return 61;
        if (value.Contains("暴雪", StringComparison.Ordinal)) return 38;
        if (value.Contains("大雪", StringComparison.Ordinal)) return 75;
        if (value.Contains("中雪", StringComparison.Ordinal)) return 73;
        if (value.Contains("阵雪", StringComparison.Ordinal)) return 85;
        if (value.Contains("米雪", StringComparison.Ordinal)) return 77;
        if (value.Contains("雪", StringComparison.Ordinal)) return 71;
        if (value.Contains("强浓雾", StringComparison.Ordinal) || value.Contains("特强浓雾", StringComparison.Ordinal)
            || value.Contains("浓雾", StringComparison.Ordinal) || value.Contains("大雾", StringComparison.Ordinal)) return 47;
        if (value.Contains("薄雾", StringComparison.Ordinal) || value.Contains("轻雾", StringComparison.Ordinal)) return 10;
        if (value.Contains("雾", StringComparison.Ordinal)) return 45;
        if (value.Contains("霾", StringComparison.Ordinal)) return 5;
        if (value.Contains("强沙尘暴", StringComparison.Ordinal)) return 34;
        if (value.Contains("沙尘暴", StringComparison.Ordinal)) return 9;
        if (value.Contains("扬沙", StringComparison.Ordinal)) return 7;
        if (value.Contains("浮尘", StringComparison.Ordinal)) return 6;
        if (value.Contains("沙尘", StringComparison.Ordinal)) return 7;
        if (value.Contains("飑", StringComparison.Ordinal)) return 18;
        if (value.Contains("阴", StringComparison.Ordinal)) return 3;
        if (value.Contains("少云", StringComparison.Ordinal)) return 1;
        if (value.Contains("多云", StringComparison.Ordinal)) return 2;
        if (value.Contains("晴", StringComparison.Ordinal)) return 0;
        return null;
    }

    // 和风天气图标代码（含全部夜间代码 150-153 / 350-351 / 456-457 与特殊代码 900/901/999）→ 扩展 WMO 4677。
    // 303（强雷阵雨）对应 WMO 97（强雷暴无冰雹），避免误判成 96 冰雹；999 与未知代码返回 null。
    public static int? FromHeFeng(string? code) => code?.Trim() switch
    {
        "100" or "150" => 0,
        "102" or "152" => 1,
        "101" or "103" or "151" or "153" => 2,
        "104" => 3,
        "300" or "350" => 80,
        "301" or "351" => 82,
        "302" => 95,
        "303" => 97,
        "304" => 96,
        "305" or "399" => 61,
        "309" => 51,
        "306" or "314" => 63,
        "307" or "308" or "310" or "311" or "312" or "315" or "316" or "317" or "318" => 65,
        "313" => 66,
        "400" => 71,
        "401" or "408" or "499" => 73,
        "402" or "409" or "410" => 75,
        "403" => 38,
        // 404 雨夹雪 / 405 雨雪 / 406/456 阵雨夹雪是雨雪混合：不并入纯雪。
        "404" or "405" or "406" or "456" => 68,
        "407" or "457" => 85,
        // 500 薄雾 / 501 雾 / 509,510,514,515 浓雾系；502,511-513 霾；504 浮尘 / 503 扬沙 / 507 沙尘暴 / 508 强沙尘暴。
        "500" => 10,
        "501" => 45,
        "509" or "510" or "514" or "515" => 47,
        "502" or "511" or "512" or "513" => 5,
        "504" => 6,
        "503" => 7,
        "507" => 9,
        "508" => 34,
        "900" or "901" => 0,
        "999" or null or "" => null,
        _ => null
    };

    // 和风昼夜专属代码直接表明昼夜，通用代码返回 null 交由太阳高度角/日出日落判定。
    public static bool? HeFengIsDay(string? code) => code?.Trim() switch
    {
        "150" or "151" or "152" or "153" or "350" or "351" or "456" or "457" => false,
        "100" or "101" or "102" or "103" or "300" or "301" or "406" or "407" => true,
        _ => null
    };

    // 蒲福风级（"3-4" 级）→ 风速 km/h，取区间的中值。解析不出风级（串里没有数字）返回 null 视为缺失：
    // 非有限值一旦写进数据会占住空位，阻断后续来源补写，来源回退因此失效。
    private static readonly double[] WindUpper = [0.2, 1.5, 3.3, 5.4, 7.9, 10.7, 13.8, 17.1, 20.7, 24.4, 28.4, 32.6, 36.9];
    public static double? FromWindPower(string? power)
    {
        if (string.IsNullOrWhiteSpace(power)) return null;
        var numbers = System.Text.RegularExpressions.Regex.Matches(power, "\\d+").Select(match => double.Parse(match.Value, CultureInfo.InvariantCulture)).ToArray();
        if (numbers.Length == 0) return null;
        double level = numbers.Average();
        // 蒲福风级对应的风速上界（m/s）：0→0.2, 1→1.5, 2→3.3, ... 12→32.6；取上界的 80% 作为代表值。
        int index = Math.Clamp((int)Math.Round(level), 0, WindUpper.Length - 1);
        return ((index == 0 ? 0 : WindUpper[index - 1]) + WindUpper[index]) / 2 * 3.6;
    }

    // 风速 km/h → 蒲福风级：按各级风速上界（m/s）反向查表，来源没给风级（Open-Meteo）时由界面调用兜底。
    public static int FromWindSpeed(double? kmh)
    {
        if (kmh is not { } speed || double.IsNaN(speed)) return -1;
        double ms = speed / 3.6;
        for (int i = 0; i < WindUpper.Length; i++) if (ms <= WindUpper[i]) return i;
        return 12;
    }

    // 风向度数 → 8 方位角度（45° 一档，0/45/…/315）。边界按远离零取整，和图标旋转共用同一档。
    public static double Compass8Angle(double deg)
    {
        if (double.IsNaN(deg)) return double.NaN;
        double d = (deg % 360 + 360) % 360;
        return Math.Round(d / 45, MidpointRounding.AwayFromZero) * 45 % 360;
    }

    // 风向文字优先的 8 方位角度：来源给了 compass/中文方位时按文字画箭头，缺失时才按度数分档。
    // 这样「西南风」一定指向左下，不会被 198° 这种 16 方位边界值重新量化成南。
    public static double Wind8Angle(string? text, double deg)
    {
        double fromText = DegreesFromText(text);
        return double.IsNaN(fromText) ? Compass8Angle(deg) : Compass8Angle(fromText);
    }

    // 风向度数 → 8 方位文字（仅 tooltip 等紧凑展示用）。
    public static string DegreeToCompass(double deg)
    {
        string[] names = [Loc.T("北", "N"), Loc.T("东北", "NE"), Loc.T("东", "E"), Loc.T("东南", "SE"),
                          Loc.T("南", "S"), Loc.T("西南", "SW"), Loc.T("西", "W"), Loc.T("西北", "NW")];
        double angle = Compass8Angle(deg);
        if (double.IsNaN(angle)) return "";
        return names[((int)angle / 45) % 8];
    }

    // AQI 国标 HJ 633 的唯一分档：0=无数据，1..6=优/良/轻度/中度/重度/严重。
    // 等级文字、逐时短标签与 Open-Meteo 的 Level 都按这一档取值，阈值只在这里写一遍；展示色在 WeatherVisuals。
    public static int AqiBand(int aqi) => aqi switch
    {
        < 0 => 0, <= 50 => 1, <= 100 => 2, <= 150 => 3, <= 200 => 4, <= 300 => 5, _ => 6
    };

    // Open-Meteo 的 us_aqi 用美国标准：同样的 140 在中国标准里是「轻度污染」，在美标里是「对敏感人群不健康」。
    public static string UsAqiText(int aqi) => aqi switch
    {
        < 0 => "",
        <= 50 => Loc.T("优", "Good"),
        <= 100 => Loc.T("中等", "Moderate"),
        <= 150 => Loc.T("对敏感人群不健康", "Unhealthy for sensitive groups"),
        <= 200 => Loc.T("不健康", "Unhealthy"),
        <= 300 => Loc.T("非常不健康", "Very unhealthy"),
        _ => Loc.T("危险", "Hazardous")
    };

    // 中文/英文风向 → 角度，供箭头与文字保持同一档。
    public static double DegreesFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return double.NaN;
        string lower = text.ToLowerInvariant();
        if (text.Contains("东北") || lower.Contains("ne")) return 45;
        if (text.Contains("东南") || lower.Contains("se")) return 135;
        if (text.Contains("西南") || lower.Contains("sw")) return 225;
        if (text.Contains("西北") || lower.Contains("nw")) return 315;
        if (text.Contains('北') || lower is "n" or "north") return 0;
        if (text.Contains('东') || lower is "e" or "east") return 90;
        if (text.Contains('南') || lower is "s" or "south") return 180;
        if (text.Contains('西') || lower is "w" or "west") return 270;
        return double.NaN;
    }
}

// JSON 小工具：容忍 number/string 混用，缺失返回 null。
public static class Json
{
    public static JsonElement? Get(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : null;
    public static string? Text(JsonElement root, string name) => Get(root, name) is { } value && value.ValueKind switch { JsonValueKind.String => true, JsonValueKind.Number => true, _ => false } ? value.ToString() : null;
    public static double? Number(JsonElement root, string name)
    {
        if (Get(root, name) is not { } value) return null;
        if (value.ValueKind == JsonValueKind.Number) return value.GetDouble();
        return double.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
    public static int? Integer(JsonElement root, string name) => Number(root, name) is { } value ? (int)Math.Round(value) : null;
    public static string Esc(string text) => Uri.EscapeDataString(text);
}
