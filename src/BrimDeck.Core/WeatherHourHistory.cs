using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrimDeck.Core;

// 天气缓存键：快照、逐时历史与来源聚合共用同一套键，避免三处各写一遍导致键漂移。
public static class WeatherKeys
{
    public static string CacheKey(City city, string sourceId) => city.StorageKey() + "|" + sourceId;
}

// 本地逐时历史：每次快照落盘时把其中的整点数据按「城市 + 整点」累积，供下一个窗口的过去小时使用。
// 和风逐小时只有未来、时光机不含今天，过去的小时先靠本机历史；本地没有的今天的小时由 Open-Meteo 补（WeatherAggregator）。
public static class WeatherHourHistory
{
    // 保留最近 48 小时：足以覆盖「过去 10 小时」，也给隔天再打开留余量。
    private const int KeepHours = 48;
    private static string Root => Path.Combine(WeatherFiles.Root, "weather", "hour-history");
    private static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly object Lock = new();
    private static readonly Dictionary<string, Dictionary<string, HourPoint>> Cache = new(StringComparer.Ordinal);
    private static string _cachedRoot = "";
    private sealed class FileFormat { public string Key { get; set; } = ""; public List<HourPoint> Hours { get; set; } = []; }

    internal static void ReleaseMemory()
    {
        lock (Lock) Cache.Clear();
    }

    private static Dictionary<string, HourPoint> LoadLocked(string key)
    {
        string root = Root;
        if (!string.Equals(_cachedRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            Cache.Clear();
            _cachedRoot = root;
        }
        if (Cache.TryGetValue(key, out var cached)) return cached;
        var result = new Dictionary<string, HourPoint>(StringComparer.Ordinal);
        try
        {
            var path = Path.Combine(root, WeatherFiles.Name(key, ".json"));
            if (File.Exists(path) && JsonSerializer.Deserialize<FileFormat>(File.ReadAllText(path), Json) is { } entry && entry.Key == key)
                foreach (var hour in entry.Hours ?? [])
                    if (!string.IsNullOrWhiteSpace(hour.Time)) result[hour.Time] = hour;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        if (Cache.Count >= 32) Cache.Clear();
        Cache[key] = result;
        return result;
    }

    internal static string Key(City city, string sourceId)
    {
        string site = !string.IsNullOrWhiteSpace(city.LocationId)
            ? Uri.EscapeDataString(city.LocationId)
            : FormattableString.Invariant($"{Uri.EscapeDataString(city.Name)}/{city.Latitude:F2}/{city.Longitude:F2}");
        return $"hourly/{site}/{sourceId}";
    }

    public static Dictionary<string, HourPoint> Read(string key)
    {
        lock (Lock) return new Dictionary<string, HourPoint>(LoadLocked(key), StringComparer.Ordinal);
    }

    internal static HourPoint? Find(string key, string hour)
    {
        lock (Lock) return LoadLocked(key).GetValueOrDefault(hour);
    }

    // 把一份快照里的整点数据并入历史，写盘失败不影响刷新。保留当前整点之前 KeepHours 小时以来的数据：预报里的小时
    // 过去之后仍留着，过去的小时和当前小时用的就是同一来源当时的预报。没有给出当前整点时以最新整点为基准。
    public static void Record(string key, IEnumerable<HourPoint> hours, string? now = null) => Merge(key, hours, now, replace: true);

    // 只在历史里还没有这个小时的数据时记下（后台读取的实况）：已有的预报不被替换。
    public static void Fill(string key, HourPoint hour, string now) => Merge(key, [hour], now, replace: false);

    private static bool Same(HourPoint a, HourPoint b)
        => a.Time == b.Time && a.Temperature == b.Temperature && a.FeelsLike == b.FeelsLike && a.Humidity == b.Humidity
            && a.Code == b.Code && a.RainProb == b.RainProb && a.PrecipMm == b.PrecipMm && a.WindKmh == b.WindKmh
            && a.WindGustKmh == b.WindGustKmh && a.WindDirDeg == b.WindDirDeg && a.PressureHpa == b.PressureHpa
            && a.Uv == b.Uv && a.DewPointC == b.DewPointC && a.CloudPercent == b.CloudPercent && a.VisibilityKm == b.VisibilityKm
            && a.Aqi == b.Aqi;

    private static void Merge(string key, IEnumerable<HourPoint> hours, string? now, bool replace)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (Lock)
        {
            var dict = LoadLocked(key);
            bool changed = false;
            // 快照直接持有 HourPoint，无需从哨兵数组还原；只挑有数据的整点入历史。
            foreach (var hour in hours)
            {
                if (string.IsNullOrWhiteSpace(hour.Time) || !hour.HasData()) continue;
                if (dict.TryGetValue(hour.Time, out var known))
                {
                    if (!replace && known.HasData()) continue;
                    if (Same(known, hour)) continue;
                }
                dict[hour.Time] = hour;
                changed = true;
            }
            if (dict.Count == 0) return;
            var newest = now is not null && ParseTime(now) is var current && current != DateTime.MinValue
                ? current : dict.Keys.Select(ParseTime).DefaultIfEmpty(DateTime.MinValue).Max();
            string cutoff = newest.AddHours(-KeepHours).ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture);
            foreach (var old in dict.Keys.Where(t => string.CompareOrdinal(t, cutoff) < 0).ToList())
            {
                dict.Remove(old);
                changed = true;
            }
            if (!changed) return;
            try
            {
                WeatherFiles.WriteAtomic(Path.Combine(Root, WeatherFiles.Name(key, ".json")),
                    JsonSerializer.Serialize(new FileFormat { Key = key, Hours = [.. dict.Values.OrderBy(p => p.Time)] }, Json));
            }
            catch { }
        }
    }

    private static DateTime ParseTime(string t)
        => DateTime.TryParseExact(t, "yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var value) ? value : DateTime.MinValue;
}
