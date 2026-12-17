using System.Globalization;
using System.Text.Json;

namespace BrimDeck.Core;

// Open-Meteo 每 15 分钟的降水，只取区域模型的真实数据。
// 文档写明 15 分钟数据“Only available in Central Europe and North America. Other regions use interpolated hourly data.”，
// 不指定模型时其他地区返回的是由逐小时推算的数值，响应里也没有字段区分，所以必须指定区域模型。
// 2026-11-30 实测（各一次取样）：
// - 只指定一个模型、地点不在范围内：400，reason 为 “No data is available for this location”。
// - 三个模型写在一次请求里：没有数据的模型被略去；剩两个以上时字段带模型后缀（precipitation_icon_d2），
//   只剩一个时字段不带后缀，看不出是哪个模型；一个都不剩时 400。
// - 再加上 best_match（任何地点都有数据）后，有区域模型时字段总带后缀；没有区域模型时只剩不带后缀的 best_match。
// 所以一个地点第一次用到时发一次“试探”请求（三个模型加 best_match），按顺序取第一个带后缀字段的模型并记住；
// 三个都没有也记住，以后不再请求。之后每次只请求记住的那个模型。
// 每个值是时间戳之前 15 分钟的累计降水量（毫米），快照里的 MinutePoint 写区间起点，所以减去 15 分钟。
public static class OpenMeteoMinutes
{
    public const int Span = 15, Points = 8;
    // 试探的顺序：中欧、法国（含西欧一部分）、北美。
    public static readonly string[] Models = ["icon_d2", "meteofrance_arome_france_hd", "ncep_rrfs_north_america"];
    // 记住“三个模型都没有数据”。
    public const string NoModel = "none";
    private const string Namespace = "openmeteo";
    // 模型的覆盖范围不会变；按最后使用时间清理的缓存（WeatherCache.Prune）会删掉长期不用的地点，到时再试探一次。
    private static readonly TimeSpan ModelLife = TimeSpan.FromDays(60);
    private static readonly TimeSpan BodyLife = TimeSpan.FromMinutes(15);

    // 仅供测试替换：发出请求并返回正文与状态。
    internal static Func<string, CancellationToken, Task<HttpResult>> Get = (url, token) => WeatherHttp.GetAsync(Namespace, url, token);

    // 从 now 起两小时、每 15 分钟一个点。这个地点没有区域模型的数据，或这次没有取到，返回 null。
    public static async Task<List<MinutePoint>?> FetchAsync(City city, Func<DateTimeOffset> now, CancellationToken token)
    {
        string site = Site(city);
        string? model = await ModelAsync(city, site, renew: false, token).ConfigureAwait(false);
        if (model is null or NoModel) return null;
        var (points, status) = await PointsAsync(city, site, model, token).ConfigureAwait(false);
        // 记住的模型不再覆盖这个地点（模型范围调整）：重新试探一次。
        if (status == 400)
        {
            model = await ModelAsync(city, site, renew: true, token).ConfigureAwait(false);
            if (model is null or NoModel) return null;
            (points, _) = await PointsAsync(city, site, model, token).ConfigureAwait(false);
        }
        return points is null ? null : Slice(points, now());
    }

    // 地点用两位小数（约 1 公里）作键，与其他 Open-Meteo 缓存一致。
    internal static string Site(City city) => FormattableString.Invariant($"{city.Latitude:0.00},{city.Longitude:0.00}");
    private static string Location(City city)
        => FormattableString.Invariant($"latitude={city.Latitude:0.####}&longitude={city.Longitude:0.####}&timezone=auto");

    // 这个地点用哪个模型：记录跨重启保存在天气缓存里。手动刷新也不重新试探（Cached），只有记住的模型返回 400 时才重来（renew）。
    private static async Task<string?> ModelAsync(City city, string site, bool renew, CancellationToken token)
    {
        using var scope = renew ? WeatherCache.Fresh() : WeatherCache.Cached();
        return await WeatherCache.GetAsync<string>(Namespace, "model15|" + site, ModelLife, async ct =>
        {
            var result = await Get($"https://api.open-meteo.com/v1/forecast?{Location(city)}&minutely_15=precipitation&forecast_minutely_15={Points}&models={string.Join(',', Models)},best_match", ct).ConfigureAwait(false);
            if (result.Status == 400) return NoModel;
            return result.Body is null ? null : PickModel(result.Body);
        }, token, allowStale: !renew).ConfigureAwait(false);
    }

    // 试探请求的回答：按顺序第一个有数值的带后缀字段；一个都没有时是 NoModel。正文不是 JSON 时为 null（不记住）。
    internal static string? PickModel(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (Json.Get(doc.RootElement, "minutely_15") is not { ValueKind: JsonValueKind.Object } minutes) return NoModel;
            foreach (string model in Models)
                if (Json.Get(minutes, "precipitation_" + model) is { ValueKind: JsonValueKind.Array } values
                    && values.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.Number))
                    return model;
            return NoModel;
        }
        catch (JsonException) { return null; }
    }

    // 只请求一个模型：多取两个点，缓存的 15 分钟里仍能从“现在”起凑满 8 个；直接缓存解析后的点列表，避免重复解析 JSON。
    private static async Task<(List<MinutePoint>? Points, int Status)> PointsAsync(City city, string site, string model, CancellationToken token)
    {
        int status = 0;
        var points = await WeatherCache.GetAsync<List<MinutePoint>>(Namespace, $"v2|minute15|{model}|{site}", BodyLife, async ct =>
        {
            var result = await Get($"https://api.open-meteo.com/v1/forecast?{Location(city)}&minutely_15=precipitation&forecast_minutely_15={Points + 2}&models={model}", ct).ConfigureAwait(false);
            status = result.Status;
            return result.Body is not null ? Parse(result.Body, "precipitation", null, limit: Points + 2) : null;
        }, token).ConfigureAwait(false);
        return (points, status);
    }

    private static List<MinutePoint>? Slice(List<MinutePoint> all, DateTimeOffset now)
    {
        var points = new List<MinutePoint>(Points);
        foreach (var point in all)
        {
            if (points.Count >= Points) break;
            if (!DateTimeOffset.TryParse(point.Time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) continue;
            if (start.AddMinutes(point.SpanMinutes > 0 ? point.SpanMinutes : Span) <= now) continue;
            points.Add(point);
        }
        return points.Any(point => point.Precip is not null) ? points : null;
    }

    // 解析 minutely_15：time 是当地时间（timezone=auto），偏移取 utc_offset_seconds。
    // 每个值属于时间戳之前的 15 分钟；now 给出时去掉已经结束的区间，从当前区间起取 8 个。
    internal static List<MinutePoint>? Parse(string body, string field, DateTimeOffset? now, int limit = Points)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (Json.Get(root, "minutely_15") is not { ValueKind: JsonValueKind.Object } minutes
                || Json.Get(minutes, "time") is not { ValueKind: JsonValueKind.Array } times
                || Json.Get(minutes, field) is not { ValueKind: JsonValueKind.Array } values) return null;
            var offset = TimeSpan.FromSeconds(Json.Integer(root, "utc_offset_seconds") ?? 0);
            var points = new List<MinutePoint>();
            for (int i = 0; i < times.GetArrayLength() && points.Count < limit; i++)
            {
                if (times[i].ValueKind != JsonValueKind.String
                    || !DateTime.TryParse(times[i].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
                var end = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset);
                if (now is { } at && end <= at) continue;
                points.Add(new MinutePoint
                {
                    Time = end.AddMinutes(-Span).ToString("yyyy-MM-ddTHH:mmzzz", CultureInfo.InvariantCulture),
                    Precip = i < values.GetArrayLength() && values[i].ValueKind == JsonValueKind.Number ? values[i].GetDouble() : null,
                    SpanMinutes = Span
                });
            }
            return points.Any(point => point.Precip is not null) ? points : null;
        }
        catch (JsonException) { return null; }
    }
}
