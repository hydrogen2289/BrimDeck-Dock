using System.Globalization;

namespace BrimDeck.Core;

// The color group of a weather warning, from its color code or, without one, its severity.
public enum WarningTone { Blue, Yellow, Orange, Red }

// Semantic hazard family for warning badges and icons.
public enum WarningIconFamily { Generic, Wind, Rain, Thunder, Cold, Heat, FogDust }

// How the weather page and the collapsed part write the readings: condition names, temperatures in the chosen unit, wind, pressure,
// distance, the UV and air quality levels, the moon phase, times, and the warnings' names. Chinese or English by the interface
// language (Loc); every value a source did not give is null and is not written.
public static class WeatherText
{
    // ---- Conditions ----

    // The WMO code's condition, as the weather page writes it beside the icon. Includes QWeather/CMA extensions:
    // 5 (haze), 6 (dust), 7 (blowing sand), 9 (sandstorm), 10 (mist), 18 (squalls), 34 (severe sandstorm),
    // 38 (blizzard), 47 (dense fog), 48 (freezing fog), 97 (heavy thunderstorm without hail).
    public static string Condition(int? code, bool day = true)
        => code is { } value ? Condition(value, day) : Loc.T("未知", "Unknown");

    public static string Condition(int code, bool day = true) => code switch
    {
        0 => day ? Loc.T("晴", "Sunny") : Loc.T("晴", "Clear"),
        1 => Loc.T("少云", "Mainly clear"),
        2 => Loc.T("多云", "Partly cloudy"),
        3 => Loc.T("阴", "Cloudy"),
        5 => Loc.T("霾", "Haze"),
        6 => Loc.T("浮尘", "Dust"),
        7 => Loc.T("扬沙", "Blowing sand"),
        9 => Loc.T("沙尘暴", "Sandstorm"),
        10 => Loc.T("薄雾", "Mist"),
        18 => Loc.T("飑", "Squalls"),
        34 => Loc.T("强沙尘暴", "Severe sandstorm"),
        38 => Loc.T("暴雪", "Blizzard"),
        45 => Loc.T("雾", "Fog"),
        47 => Loc.T("浓雾", "Dense fog"),
        48 => Loc.T("冻雾", "Freezing fog"),
        51 => Loc.T("毛毛雨", "Light drizzle"),
        53 => Loc.T("毛毛雨", "Drizzle"),
        55 => Loc.T("浓毛毛雨", "Dense drizzle"),
        56 or 57 or 66 or 67 => Loc.T("冻雨", "Freezing rain"),
        61 => Loc.T("小雨", "Light rain"),
        63 => Loc.T("中雨", "Rain"),
        65 => Loc.T("大雨", "Heavy rain"),
        68 or 69 => Loc.T("雨夹雪", "Sleet"),
        71 => Loc.T("小雪", "Light snow"),
        73 => Loc.T("中雪", "Snow"),
        75 => Loc.T("大雪", "Heavy snow"),
        77 => Loc.T("米雪", "Snow grains"),
        80 or 81 => Loc.T("阵雨", "Showers"),
        82 => Loc.T("强阵雨", "Heavy showers"),
        85 or 86 => Loc.T("阵雪", "Snow showers"),
        95 => Loc.T("雷阵雨", "Thunderstorm"),
        97 => Loc.T("强雷阵雨", "Heavy thunderstorm"),
        96 or 99 => Loc.T("雷阵雨伴冰雹", "Thunderstorm with hail"),
        _ => Loc.T("未知", "Unknown")
    };

    // Snapshot condition label: preserves QWeather 900/901 (Hot/Cold) and raw text when code is unknown.
    public static string Condition(WeatherSnapshot s)
    {
        if (s.Current.Condition is { Length: > 0 } raw)
        {
            string trimmed = raw.Trim();
            if (trimmed is "热" or "Hot") return Loc.T("高温", "Hot");
            if (trimmed is "冷" or "Cold") return Loc.T("严寒", "Cold");
            if (trimmed.Length > 0 && s.Current.Code is null && (!Loc.IsEnglish || trimmed.All(ch => ch < 128))) return trimmed;
        }
        return Condition(s.Current.Code, s.IsDay);
    }

    // A day's weather: the day's, and "多云转小雨" when the night's differs. The source's own words come first.
    public static string DayCondition(DayPoint day)
    {
        string? Words(string? text, int? code, bool daytime) => !string.IsNullOrWhiteSpace(text) ? text.Trim() : code is { } c ? Condition(c, daytime) : null;
        string? first = Words(day.Condition, day.Code, true), second = Words(day.NightCondition, day.NightCode, false);
        if (first is null) return second ?? "";
        if (second is null || second == first || second == Condition(0, false) && first == Condition(0, true)) return first;
        return Loc.T(first + "转" + second, first + " to " + Lower(second));
    }

    private static string Lower(string text) => text.Length > 0 && char.IsUpper(text[0]) && (text.Length == 1 || !char.IsUpper(text[1])) ? char.ToLowerInvariant(text[0]) + text[1..] : text;

    public static bool Precipitation(int? code) => code is 38 or (>= 51 and <= 69) or (>= 71 and <= 77) or (>= 80 and <= 86) or (>= 95 and <= 99);
    public static bool Snow(int? code) => code is 38 or (>= 71 and <= 77) or 85 or 86;
    public static bool Sleet(int? code) => code is 68 or 69;
    // Clear (0, 1), partly cloudy (2) or overcast (3 and the fogs, haze and dust): what "转晴" and "转阴" compare.
    public static int Sky(int? code) => code switch { 0 or 1 => 0, 2 => 1, null => -1, _ when Precipitation(code) => -1, _ => 2 };

    // ---- Numbers ----

    public static double Temperature(double celsius, TemperatureUnit unit) => unit == TemperatureUnit.Fahrenheit ? celsius * 9 / 5 + 32 : celsius;

    // A temperature always carries its unit, "13°C", "-18°C", "55°F": the degree sign alone is an angle's. Two characters, "°" and
    // "C", not the single "℃". Null where there is no value.
    public static string? Degree(double? celsius, TemperatureUnit unit) => Figure(celsius, unit) is { } figure ? figure + Unit(unit) : null;

    // The figure alone, "13", for the large temperature that sets its unit apart in smaller type.
    public static string? Figure(double? celsius, TemperatureUnit unit)
        => celsius is { } c && double.IsFinite(c) ? Whole(Temperature(c, unit)).ToString(CultureInfo.InvariantCulture) : null;

    public static string Unit(TemperatureUnit unit) => unit == TemperatureUnit.Fahrenheit ? "°F" : "°C";

    // A day's range with one unit, the low first: "7～15°C", "49–61°F"; a single temperature where the source gives only one.
    public static string? Range(double? lowC, double? highC, TemperatureUnit unit)
    {
        if (Figure(lowC, unit) is not { } low) return Degree(highC, unit);
        if (Figure(highC, unit) is not { } high) return Degree(lowC, unit);
        return low + Loc.T("～", "–") + high + Unit(unit);
    }

    // Rounded half away from zero, and never "-0".
    public static int Whole(double value) { int whole = (int)Math.Round(value, MidpointRounding.AwayFromZero); return whole == 0 ? 0 : whole; }

    // A difference of temperatures in the unit (a degree Celsius is 1.8 °F).
    public static int Difference(double celsius, TemperatureUnit unit) => Whole(unit == TemperatureUnit.Fahrenheit ? celsius * 1.8 : celsius);

    public static string Percent(double value) => Whole(value).ToString(CultureInfo.InvariantCulture) + "%";

    // The wind's direction in eight points: the source's words first, else its degrees. "东北" / "NE"; null without either.
    public static string? Direction(string? text, double? degrees)
    {
        double angle = WeatherCodes.DegreesFromText(text);
        if (double.IsNaN(angle) && degrees is { } d && double.IsFinite(d)) angle = d;
        if (double.IsNaN(angle)) return null;
        string name = WeatherCodes.DegreeToCompass(angle);
        return name.Length == 0 ? null : name;
    }

    // The wind as the readings write it: "东北 3 级", "W 12 mph"; with wind true the Chinese direction is "东北风" (the details,
    // the hour's tip). The scale is the source's where it gave one, else counted from the speed.
    public static string? Wind(double? kmh, string? direction, double? degrees, int? scale, WindUnit unit, bool wind = false)
    {
        string? toward = Direction(direction, degrees);
        string? strength = WindStrength(kmh, scale, unit);
        if (strength is null) return toward is null ? null : wind ? Loc.T(toward + "风", toward) : toward;
        if (toward is null) return strength;
        return Loc.T((wind ? toward + "风" : toward) + " " + strength, toward + " " + strength);
    }

    public static string? WindStrength(double? kmh, int? scale, WindUnit unit)
    {
        if (unit == WindUnit.Scale)
        {
            int level = scale ?? (kmh is { } speed && double.IsFinite(speed) ? WeatherCodes.FromWindSpeed(speed) : -1);
            return level < 0 ? null : Loc.T(level + " 级", "force " + level);
        }
        if (kmh is not { } value || !double.IsFinite(value)) return null;
        return unit switch
        {
            WindUnit.Ms => Whole(value / 3.6) + " m/s",
            WindUnit.Mph => Whole(value / 1.609344) + " mph",
            _ => Whole(value) + " km/h"
        };
    }

    public static string? Pressure(double? hpa, TemperatureUnit unit) => hpa is not { } value || !double.IsFinite(value) ? null
        : unit == TemperatureUnit.Fahrenheit ? (value * 0.0295299830714).ToString("0.00", CultureInfo.InvariantCulture) + " inHg"
        : Whole(value).ToString(CultureInfo.InvariantCulture) + " hPa";

    public static string? Distance(double? km, TemperatureUnit unit)
    {
        if (km is not { } value || !double.IsFinite(value)) return null;
        double shown = unit == TemperatureUnit.Fahrenheit ? value / 1.609344 : value;
        string number = shown < 10 ? shown.ToString("0.#", CultureInfo.InvariantCulture) : Whole(shown).ToString(CultureInfo.InvariantCulture);
        return number + (unit == TemperatureUnit.Fahrenheit ? " mi" : " km");
    }

    // "2 弱" / "3 Moderate": the WHO's UV levels.
    public static string? Uv(double? index)
    {
        if (index is not { } value || !double.IsFinite(value)) return null;
        int whole = Math.Max(0, Whole(value));
        string level = whole switch
        {
            <= 2 => Loc.T("弱", "Low"), <= 5 => Loc.T("中等", "Moderate"), <= 7 => Loc.T("强", "High"),
            <= 10 => Loc.T("很强", "Very high"), _ => Loc.T("极强", "Extreme")
        };
        return whole + " " + level;
    }

    // The air quality's level in a word or two, for the six bands both standards share (WeatherCodes.AqiBand).
    public static string AirLevel(int aqi) => WeatherCodes.AqiBand(aqi) switch
    {
        1 => Loc.T("优", "Good"), 2 => Loc.T("良", "Moderate"), 3 => Loc.T("轻度", "Sensitive"),
        4 => Loc.T("中度", "Unhealthy"), 5 => Loc.T("重度", "Very unhealthy"), 6 => Loc.T("严重", "Hazardous"), _ => ""
    };

    // The six bands' colors, which are the data's own (the first five are the notices' backlight swatches, NoticeStyle.Swatches).
    public static readonly string[] AirColors = ["#6CC892", "#E2BD6E", "#EDA067", "#EC7B7B", "#A88DEE", "#9A5B6B"];

    // The standard beside the air quality's heading when it is not China's ("US AQI").
    public static string? AirStandard(string? standard) => standard switch
    {
        "us_aqi" => "US AQI",
        "qaqi" => Loc.T("和风 AQI", "QWeather AQI"),
        _ => null
    };

    // The moon's phase on a date: unified on the 2026-09-26 16:49 UTC full moon epoch with WeatherDotSky.MoonAge.
    public static string MoonPhase(DateOnly date)
    {
        double age = WeatherDotSky.MoonAge(new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc)));
        int phase = (int)Math.Floor(age * 8.0 + 0.5) % 8;
        return phase switch
        {
            0 => Loc.T("新月", "New moon"), 1 => Loc.T("蛾眉月", "Waxing crescent"), 2 => Loc.T("上弦月", "First quarter"),
            3 => Loc.T("盈凸月", "Waxing gibbous"), 4 => Loc.T("满月", "Full moon"), 5 => Loc.T("亏凸月", "Waning gibbous"),
            6 => Loc.T("下弦月", "Last quarter"), _ => Loc.T("残月", "Waning crescent")
        };
    }

    // ---- Times ----

    // A local clock time: "16:59" / "4:59 PM".
    public static string Clock(DateTime time) => Loc.IsEnglish ? time.ToString("h:mm tt", CultureInfo.InvariantCulture) : time.ToString("HH:mm", CultureInfo.InvariantCulture);
    // An hour of the hours chart: "17时" / "5 PM".
    public static string Hour(int hour) => Loc.IsEnglish ? (hour % 12 == 0 ? 12 : hour % 12) + (hour < 12 ? " AM" : " PM") : hour + "时";
    public static string Weekday(DayOfWeek day) => Loc.IsEnglish ? CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(day) : "周" + "日一二三四五六"[(int)day];

    // "yyyy-MM-ddTHH:mm" as the sources give local times, or null.
    public static DateTime? Local(string? text)
        => text is { Length: >= 10 } && DateTime.TryParse(text.Length > 16 ? text[..16] : text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    // ---- Warnings ----

    public static WarningTone Tone(WarningItem warning) => (warning.Level ?? "").Trim().ToLowerInvariant() switch
    {
        "yellow" or "amber" or "moderate" => WarningTone.Yellow,
        "orange" or "severe" => WarningTone.Orange,
        "red" or "purple" or "black" or "extreme" => WarningTone.Red,
        _ => WarningTone.Blue
    };

    // Classifies a warning into one of 7 hazard families for visual badges and icons.
    public static WarningIconFamily WarningIcon(WarningItem warning)
    {
        string text = ((warning.Type ?? "") + " " + (warning.Title ?? "")).ToLowerInvariant();
        if (ContainsAny(text, "雷", "冰雹", "thunder", "lightning", "hail")) return WarningIconFamily.Thunder;
        if (ContainsAny(text, "大风", "台风", "飓风", "龙卷", "阵风", "飑", "gale", "wind", "typhoon", "hurricane", "tornado", "squall", "tropical storm")) return WarningIconFamily.Wind;
        if (ContainsAny(text, "暴雨", "降雨", "洪水", "内涝", "山洪", "地质", "泥石流", "积水", "rain", "flood", "tsunami", "surf", "rip current")) return WarningIconFamily.Rain;
        if (ContainsAny(text, "寒潮", "暴雪", "降雪", "大雪", "结冰", "冰冻", "冻雨", "霜冻", "低温", "冷", "cold", "snow", "blizzard", "freeze", "frost", "ice", "winter", "avalanche")) return WarningIconFamily.Cold;
        if (ContainsAny(text, "高温", "干旱", "热浪", "火险", "森林火", "草原火", "heat", "drought", "fire", "red flag")) return WarningIconFamily.Heat;
        if (ContainsAny(text, "雾", "霾", "沙尘", "扬沙", "浮尘", "空气", "fog", "haze", "dust", "smoke", "air quality")) return WarningIconFamily.FogDust;
        return WarningIconFamily.Generic;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var n in needles)
            if (haystack.Contains(n, StringComparison.Ordinal)) return true;
        return false;
    }

    // A warning's name: "大风黄色预警" / "Yellow warning: Gale". Preserves Black/White color levels (HK/Macau/Guangdong)
    // and avoids inventing a fake "蓝色预警" when the source gave no recognizable level.
    private static readonly string[] Kinds = ["Warning", "Watch", "Advisory", "Statement", "Emergency", "Alert", "Outlook", "Message"];
    public static string WarningName(WarningItem warning)
    {
        string type = (warning.Type ?? "").Trim();
        if (type.Length == 0) return (warning.Title ?? "").Trim();
        if (WeatherAlerted.FromNws(warning) || Kinds.Any(kind => type.EndsWith(" " + kind, StringComparison.OrdinalIgnoreCase))) return type;
        // QWeather's Chinese event names already end in "预警" for a few kinds; the color word goes before it.
        if (type.EndsWith("预警", StringComparison.Ordinal)) type = type[..^2];
        string raw = (warning.Level ?? "").Trim().ToLowerInvariant();
        return raw switch
        {
            "black" => Loc.T(type + "黑色预警", "Black warning: " + type),
            "white" => Loc.T(type + "白色预警", "White warning: " + type),
            "red" or "purple" or "extreme" => Loc.T(type + "红色预警", "Red warning: " + type),
            "orange" or "severe" => Loc.T(type + "橙色预警", "Orange warning: " + type),
            "yellow" or "amber" or "moderate" => Loc.T(type + "黄色预警", "Yellow warning: " + type),
            "blue" or "minor" => Loc.T(type + "蓝色预警", "Blue warning: " + type),
            _ => Loc.T(type + "预警", "Warning: " + type)
        };
    }

    // Concise lifecycle status label for a warning: Upcoming / ExpiringSoon / Active expiry clock.
    public static string WarningStatusText(WarningItem warning, DateTimeOffset now)
    {
        if (warning.EffectiveAt is { } eff && eff > now)
        {
            var wait = eff - now;
            if (wait.TotalMinutes < 60)
            {
                int mins = Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes));
                return Loc.T($"{mins} 分钟后生效", $"Starts in {mins}m");
            }
            int hrs = Math.Max(1, (int)Math.Round(wait.TotalHours));
            return Loc.T($"约 {hrs} 小时后生效", $"Starts in {hrs}h");
        }
        if (warning.ExpireTime is { } exp && exp > now)
        {
            var left = exp - now;
            if (left <= TimeSpan.FromMinutes(30))
            {
                int mins = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
                return Loc.T($"{mins} 分钟后解除", $"Ends in {mins}m");
            }
            var local = exp.ToOffset(now.Offset).DateTime;
            string when = local.Date == now.DateTime.Date ? Clock(local) : local.ToString("M/d ", CultureInfo.InvariantCulture) + Clock(local);
            return Loc.T($"有效至 {when}", $"Until {when}");
        }
        return "";
    }

    // Which service each part of the data came from, for the footer's tooltip, where it names one source only: one line for each
    // source text, its parts before it ("逐小时、逐日：小米天气"), in the page's order. Null where all parts share one service.
    private static readonly (WeatherDomain Domain, string Chinese, string English)[] Parts =
    [
        (WeatherDomain.Current, "实况", "Now"), (WeatherDomain.Minutely, "两小时降水", "Next two hours"), (WeatherDomain.Hourly, "逐小时", "Hourly"),
        (WeatherDomain.Daily, "逐日", "Daily"), (WeatherDomain.History, "昨天", "Yesterday"), (WeatherDomain.Air, "空气质量", "Air quality"),
        (WeatherDomain.Indices, "生活指数", "Indices"), (WeatherDomain.Warning, "预警", "Warnings")
    ];
    public static string? SourceList(IReadOnlyDictionary<string, string> sources)
    {
        var given = Parts.Select(part => (Name: Loc.T(part.Chinese, part.English), Source: sources.GetValueOrDefault(part.Domain.ToString())?.Trim() ?? ""))
            .Where(part => part.Source.Length > 0).ToList();
        var services = given.SelectMany(part => part.Source.Split(" + ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.Ordinal);
        if (services.Count() <= 1) return null;
        return string.Join("\n", given.GroupBy(part => part.Source, StringComparer.Ordinal)
            .Select(group => string.Join(Loc.T("、", ", "), group.Select(part => part.Name)) + Loc.T("：", ": ") + group.Key));
    }

    // How many more warnings there are, after the first's name: "等 2 条" (all of them) / "+1" (the others).
    public static string WarningCount(int count) => count <= 1 ? "" : Loc.T($" 等 {count} 条", $" +{count - 1}");

    // A warning's text in paragraphs: a single line break inside a paragraph (the National Weather Service breaks its lines at a
    // width) joins its lines with a space; an empty line starts a new paragraph.
    public static List<string> Paragraphs(string? text)
    {
        var paragraphs = new List<string>();
        string all = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (var block in System.Text.RegularExpressions.Regex.Split(all, @"\n[ \t]*\n"))
        {
            string joined = string.Join(" ", block.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
            if (joined.Length > 0) paragraphs.Add(joined);
        }
        return paragraphs;
    }

    // The warnings still in force, deduplicated and ordered by severity (Red > Orange > Yellow > Blue),
    // with active warnings ahead of upcoming ones and newest first.
    public static WarningItem[] Active(IEnumerable<WarningItem> warnings, DateTimeOffset now)
        => Active(warnings, now, fetchedAt: null);

    public static WarningItem[] Active(IEnumerable<WarningItem> warnings, DateTimeOffset now, DateTimeOffset? fetchedAt)
    {
        var live = new List<WarningItem>();
        foreach (var warning in warnings)
        {
            if (warning.ExpireTime is { } expiry && expiry <= now) continue;
            // Warnings without an explicit expiry (Xiaomi) cannot linger indefinitely on an offline cached snapshot.
            if (warning.ExpireTime is null && fetchedAt is { } fetched && now - fetched > TimeSpan.FromHours(12)) continue;
            live.Add(warning);
        }
        if (live.Count == 0) return [];
        var superseded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in live)
            if (w.SupersedesIds is { Length: > 0 } ids)
                foreach (var id in ids)
                    if (!string.IsNullOrWhiteSpace(id)) superseded.Add(id.Trim());
        if (superseded.Count > 0)
            live.RemoveAll(w => !string.IsNullOrWhiteSpace(w.Id) && superseded.Contains(w.Id.Trim()));

        // Deduplicate only identical alerts (same type + tone + sender + effective/expiry window), preserving distinct
        // time windows (e.g. an active alert now and a separate upcoming alert hours later from the same issuer).
        var deduped = new List<WarningItem>(live.Count);
        var byKey = new Dictionary<(string Type, WarningTone Tone, string Sender, DateTimeOffset? EffectiveAt, DateTimeOffset? ExpireTime), int>();
        foreach (var w in live)
        {
            string t = (w.Type ?? "").Trim();
            if (t.Length == 0) { deduped.Add(w); continue; }
            var key = (t.ToLowerInvariant(), Tone(w), (w.Sender ?? "").Trim().ToLowerInvariant(), w.EffectiveAt, w.ExpireTime);
            if (!byKey.TryGetValue(key, out int idx))
            {
                byKey[key] = deduped.Count;
                deduped.Add(w);
            }
            else
            {
                var prev = deduped[idx];
                bool newer = (w.IssuedAt ?? DateTimeOffset.MinValue) > (prev.IssuedAt ?? DateTimeOffset.MinValue);
                if (newer) deduped[idx] = w;
            }
        }

        return deduped
            .OrderByDescending(Tone)
            .ThenBy(w => w.EffectiveAt is { } eff && eff > now ? 1 : 0)
            .ThenByDescending(w => w.IssuedAt ?? DateTimeOffset.MinValue)
            .ToArray();
    }
}
