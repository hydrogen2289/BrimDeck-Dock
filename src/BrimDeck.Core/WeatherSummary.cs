namespace BrimDeck.Core;

// What the next two hours of precipitation look like: a bar for each span of the source's minutes, 24 of five minutes or 8 of
// fifteen, each the millimetres that fall in its span (0 where dry, NaN where the source's minutes do not reach), and when it starts and stops, in
// minutes from now (whole spans). Snow: the precipitation at its start is
// snow. A bar the minutes do not cover says nothing: it is neither rain nor dry.
public sealed record RainOutlook(double[] Bars, int? StartsIn, int? StopsIn, bool Snow, int BarMinutes = WeatherSummary.BarMinutes, bool Sleet = false)
{
    public bool Raining => StartsIn == 0;
    public bool Any => StartsIn is not null;
}

// The weather page's one-sentence summary and the rain alert, from what the snapshot has. The rules are few:
//   1. Precipitation within two hours (from the minutes): when it starts and stops. QWeather's own words for its minutes are used
//      as they are.
//   2. Else precipitation within 24 hours (from the hours): from when.
//   3. Else a change to clear or to overcast within 12 hours; else "no precipitation within 24 hours".
//   4. Then tonight's low (before 20:00), and the difference from yesterday's high when it is 3 degrees or more.
public static class WeatherSummary
{
    public const int Bars = 24, BarMinutes = 5;

    // The minutes from now as 24 five-minute bars. Null when the source gave no minutes covering now.
    public static RainOutlook? Outlook(WeatherSnapshot s, DateTimeOffset now)
    {
        if (s.Minutes.Length == 0) return null;
        var points = s.Minutes
            .Select(point => (At: WeatherClock.MinuteAt(s, point.Time), Span: point.SpanMinutes > 0 ? point.SpanMinutes : BarMinutes, point.Precip, point.PrecipType))
            .Where(point => point.At is not null && point.Precip is not null)
            .Select(point => (At: point.At!.Value, point.Span, Precip: point.Precip!.Value, point.PrecipType))
            .OrderBy(point => point.At).ToList();
        if (points.Count == 0) return null;
        // The bars are as long as the source's spans: 24 of five minutes (QWeather), 8 of fifteen (Open-Meteo's regional models).
        int span = Math.Clamp(points.Max(point => point.Span), BarMinutes, 60), count = 120 / span;
        var bars = Enumerable.Repeat(double.NaN, count).ToArray();
        var barTypes = new string?[count];
        for (int i = 0; i < count; i++)
        {
            var at = now.AddMinutes(i * span + span / 2.0);
            foreach (var (from, length, precip, pType) in points)
            {
                if (at < from || at >= from.AddMinutes(length)) continue;
                bars[i] = Math.Max(0, precip) * span / length;
                barTypes[i] = pType;
                break;
            }
        }
        // Minutes that end before now, or start later, say nothing about now.
        if (double.IsNaN(bars[0])) return null;
        int start = Array.FindIndex(bars, bar => bar > 0);
        int? startsIn = start < 0 ? null : start == 0 ? 0 : start * span;
        int? stopsIn = null;
        if (start >= 0)
        {
            // The first dry bar after the start; a bar without data before it leaves the end unknown.
            int stop = Array.FindIndex(bars, start, bar => !(bar > 0));
            if (stop > 0 && !double.IsNaN(bars[stop])) stopsIn = stop * span;
        }
        // What falls at the start: sleet when the minute's type says so ("mixed", as QWeather's and Open-Meteo's current conditions
        // write it) or the hour it falls in is sleet (68, 69), whatever the minute's own type; else the minute's type, else the
        // hour's code. Without either, the current conditions' type.
        bool sleet = false, snow = false;
        if (start >= 0)
        {
            var hour = HourAt(s, now.AddMinutes(start * span));
            string? type = barTypes[start] is { Length: > 0 } own ? own : hour is null ? s.PrecipType : null;
            sleet = Sleet(type) || hour is not null && WeatherText.Sleet(hour.Code);
            snow = !sleet && (type is { Length: > 0 } ? string.Equals(type, "snow", StringComparison.OrdinalIgnoreCase) : hour is not null && WeatherText.Snow(hour.Code));
        }
        return new RainOutlook(bars, startsIn, stopsIn, snow, span, sleet);
    }

    private static bool Sleet(string? type)
        => string.Equals(type, "mixed", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "sleet", StringComparison.OrdinalIgnoreCase);

    // The hour of the hours list that holds a time, by the city's clock.
    private static HourPoint? HourAt(WeatherSnapshot s, DateTimeOffset at)
    {
        string key = at.ToString("yyyy-MM-ddTHH:00", System.Globalization.CultureInfo.InvariantCulture);
        return s.Hours.FirstOrDefault(hour => hour.Time == key);
    }

    // Whether an hour is wet: its weather is precipitation, or its chance of it is 60 % or more.
    public static bool Wet(HourPoint hour) => WeatherText.Precipitation(hour.Code) || hour.RainProb >= 60;

    public static string Sentence(WeatherSnapshot s, DateTimeOffset now, TemperatureUnit unit) => string.Join(Loc.T("", " "), Sentences(s, now, unit));

    // The summary's sentences, the most pressing first, each whole: a page short of room shows the first ones only.
    public static List<string> Sentences(WeatherSnapshot s, DateTimeOffset now, TemperatureUnit unit)
    {
        var parts = new List<string>();
        var hours = s.Hours.Select(hour => (Hour: hour, Time: WeatherText.Local(hour.Time))).Where(item => item.Time is not null).Select(item => (item.Hour, Time: item.Time!.Value)).ToList();
        var local = now.DateTime;
        var outlook = Outlook(s, now);
        // In Chinese the source's own sentence for the day (Xiaomi Weather's) stands for the rules, after precipitation within two
        // hours as before; the source writes Chinese only, so English keeps the rules.
        string sourceSentence = Loc.IsEnglish ? "" : (s.Summary ?? "").Trim();
        bool sourceSaid = false;
        if (outlook is { Any: true } minutes)
        {
            string own = (s.MinuteSummary ?? "").Trim();
            parts.Add(own.Length > 0 ? Ended(own) : MinuteWords(minutes, hours, local));
        }
        else if (sourceSentence.Length > 0) { parts.Add(Ended(sourceSentence)); sourceSaid = true; }
        else if (hours.Count > 0)
        {
            // Minutes that see two dry hours outweigh the hours for those two hours.
            var from = outlook is not null && outlook.Bars.All(bar => !double.IsNaN(bar)) ? local.AddHours(2) : local.AddHours(-1);
            int wet = hours.FindIndex(item => item.Time >= from && item.Time < local.AddHours(24) && Wet(item.Hour));
            if (wet >= 0)
            {
                var (hour, time) = hours[wet];
                bool snow = WeatherText.Snow(hour.Code);
                bool sleet = WeatherText.Sleet(hour.Code);
                DateTime? dry = null;
                foreach (var item in hours.Skip(wet)) if (!Wet(item.Hour)) { dry = item.Time; break; }
                string noun = sleet ? "雨夹雪" : snow ? "雪" : "雨";
                string nounEn = sleet ? "Sleet" : snow ? "Snow" : "Rain";
                parts.Add(time <= local
                    ? Until(noun, nounEn, dry)
                    : Loc.T($"{Period(time, local)}起有{noun}。", $"{nounEn} from {EnglishPeriod(time, local)}."));
            }
            else parts.Add(Change(s, hours, local) ?? Loc.T("24 小时内无降水。", "No rain in the next 24 hours."));
        }
        // The night's low is the rules' own; with the source's sentence only the difference from yesterday follows it.
        string? night = sourceSaid ? null : Night(hours, local, unit), yesterday = Yesterday(s, unit);
        if (night is not null || yesterday is not null)
        {
            if (night is not null && yesterday is not null) parts.Add(Loc.T($"{night}，{yesterday}。", $"{Capital(night)}, {yesterday}."));
            else parts.Add(Loc.T((night ?? yesterday) + "。", Capital(night ?? yesterday!) + "."));
        }
        return parts;
    }

    private static string Ended(string text) => text.EndsWith('。') || text.EndsWith('.') || text.EndsWith('！') || text.EndsWith('!') ? text : text + Loc.T("。", ".");
    private static string Capital(string text) => text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    private static string MinuteWords(RainOutlook rain, List<(HourPoint Hour, DateTime Time)> hours, DateTime now)
    {
        string what = rain.Sleet ? "雨夹雪" : rain.Snow ? "雪" : "雨";
        string whatEn = rain.Sleet ? "Sleet" : rain.Snow ? "Snow" : "Rain";
        // Where the minutes do not see it stop, the first dry hour after its start does.
        DateTime? dryHour = null;
        if (rain.StopsIn is null)
        {
            var start = now.AddMinutes(rain.StartsIn ?? 0);
            var dry = hours.FirstOrDefault(item => item.Time > start && !Wet(item.Hour));
            if (dry != default) dryHour = dry.Time;
        }
        if (rain.Raining)
            return rain.StopsIn is { } stops ? Loc.T($"{what}将在 {stops} 分钟后停。", $"{whatEn} stopping in {stops} min.") : Until(what, whatEn, dryHour);
        string begin = Loc.T($"{rain.StartsIn} 分钟后开始下{what}", $"{whatEn} starting in {rain.StartsIn} min");
        // Its end by the clock, "16 时前后停": minutes after a start would be read as minutes from now.
        if (rain.StopsIn is { } stop)
        {
            var at = now.AddMinutes(stop).AddMinutes(30);
            return Loc.T($"{begin}，{at.Hour} 时前后停。", $"{begin}, stopping around {WeatherText.Hour(at.Hour)}.");
        }
        if (dryHour is { } end) return Loc.T($"{begin}，{end.Hour} 时前后停。", $"{begin}, stopping around {WeatherText.Hour(end.Hour)}.");
        return Loc.T(begin + "。", begin + ".");
    }

    private static string Until(bool snow, DateTime? dry)
        => Until(snow ? "雪" : "雨", snow ? "Snow" : "Rain", dry);

    private static string Until(string what, string whatEn, DateTime? dry)
    {
        return dry is { } end
            ? Loc.T($"{what}将持续到 {end.Hour} 时前后。", $"{whatEn} continuing until around {WeatherText.Hour(end.Hour)}.")
            : Loc.T($"{what}将持续一整天。", $"{whatEn} continuing all day.");
    }

    // "傍晚起转晴" when the sky turns clear, or overcast, for two hours or more within the next 12.
    private static string? Change(WeatherSnapshot s, List<(HourPoint Hour, DateTime Time)> hours, DateTime now)
    {
        int sky = WeatherText.Sky(s.WeatherCode);
        if (sky < 0) return null;
        var ahead = hours.Where(item => item.Time > now && item.Time <= now.AddHours(12)).ToList();
        for (int i = 0; i + 1 < ahead.Count; i++)
        {
            int next = WeatherText.Sky(ahead[i].Hour.Code);
            if (next < 0 || next == sky || WeatherText.Sky(ahead[i + 1].Hour.Code) != next) continue;
            bool clearing = next == 0 && sky > 0, clouding = next == 2 && sky < 2;
            if (!clearing && !clouding) continue;
            string now2 = WeatherText.Condition(s.WeatherCode ?? 2, s.IsDay);
            string lead = now.Hour < 18 ? "今天" : "今夜";
            return clearing
                ? Loc.T($"{lead}{now2}，{Period(ahead[i].Time, now)}起转晴。", $"{now2} now, clearing {EnglishPeriod(ahead[i].Time, now)}.")
                : Loc.T($"{lead}{now2}，{Period(ahead[i].Time, now)}起转阴。", $"{now2} now, turning cloudy {EnglishPeriod(ahead[i].Time, now)}.");
        }
        return null;
    }

    // Tonight's low before 20:00: the coldest hour from 20:00 to 07:00.
    private static string? Night(List<(HourPoint Hour, DateTime Time)> hours, DateTime now, TemperatureUnit unit)
    {
        if (now.Hour < 6 || now.Hour >= 20) return null;
        var from = now.Date.AddHours(20);
        var low = hours.Where(item => item.Time >= from && item.Time <= from.AddHours(11) && item.Hour.Temperature is not null)
            .Select(item => item.Hour.Temperature!.Value).DefaultIfEmpty(double.NaN).Min();
        if (!double.IsFinite(low)) return null;
        string degree = WeatherText.Degree(low, unit)!;
        return Loc.T($"夜间降到 {degree}", $"down to {degree} tonight");
    }

    // Today's high against yesterday's, when they differ by 3 degrees or more.
    private static string? Yesterday(WeatherSnapshot s, TemperatureUnit unit)
    {
        int today = Array.FindIndex(s.Days, day => day.Date == s.Today);
        if (today < 1 || s.Days[today].HighC is not { } high || s.Days[today - 1].HighC is not { } before) return null;
        int difference = WeatherText.Whole(high) - WeatherText.Whole(before);
        if (Math.Abs(difference) < 3) return null;
        string shown = Math.Abs(WeatherText.Difference(difference, unit)).ToString(System.Globalization.CultureInfo.InvariantCulture) + WeatherText.Unit(unit);
        return difference > 0 ? Loc.T($"比昨天高 {shown}", $"{shown} warmer than yesterday") : Loc.T($"比昨天低 {shown}", $"{shown} cooler than yesterday");
    }

    // A time of day in words, with "明天" when it is tomorrow: 凌晨, 早晨, 上午, 中午, 下午, 傍晚, 夜间.
    private static string Period(DateTime time, DateTime now)
    {
        string day = time.Date > now.Date ? "明天" : "";
        string part = time.Hour switch { < 6 => "凌晨", < 9 => "早晨", < 12 => "上午", < 14 => "中午", < 17 => "下午", < 20 => "傍晚", _ => "夜间" };
        if (day.Length == 0 && time.Hour >= 20) return "夜间";
        return day + part;
    }

    private static string EnglishPeriod(DateTime time, DateTime now)
    {
        bool tomorrow = time.Date > now.Date;
        string part = time.Hour switch { < 6 => "overnight", < 12 => "morning", < 14 => "around noon", < 17 => "afternoon", < 20 => "evening", _ => "tonight" };
        if (part == "overnight") return "overnight";
        if (part == "around noon") return tomorrow ? "tomorrow around noon" : "around noon";
        if (part == "tonight") return tomorrow ? "tomorrow night" : "tonight";
        return (tomorrow ? "tomorrow " : "this ") + part;
    }

    // The rain alert's words: "25 分钟后有雨" / "Rain in 25 min".
    public static string RainAlert(RainOutlook rain)
    {
        string what = rain.Sleet ? "雨夹雪" : rain.Snow ? "雪" : "雨";
        string whatEn = rain.Sleet ? "Sleet" : rain.Snow ? "Snow" : "Rain";
        return Loc.T($"{rain.StartsIn} 分钟后有{what}", $"{whatEn} in {rain.StartsIn} min");
    }
}
