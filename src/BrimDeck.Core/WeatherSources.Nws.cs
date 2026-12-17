using System.Globalization;
using System.Text.Json;

namespace BrimDeck.Core;

// 美国国家气象局（api.weather.gov）的预警：免费、不需要密钥，只提供 Warning 一个域。
// 文档要求带能识别应用的 User-Agent（“A User Agent is required to identify your application.”）：只写应用名和版本。
// 2026-11-30 实测：西雅图返回两条（Coastal Flood Warning、Wind Advisory）；东京的坐标返回 400，
// detail 为 “Parameter "point" is invalid: out of bounds”。
// 只对美国的地点请求：国家代码是 US 时请求，是别的国家时不请求；地点没有国家代码时（例如较早保存的城市），
// 第一次请求的回答决定这个地点在不在范围内，400 记为不在、200 记为在，以后不再试探。
public sealed class NwsSource : IWeatherSource
{
    public const string Id = "nws";
    private static readonly TimeSpan AlertLife = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PlaceLife = TimeSpan.FromDays(60);
    private const string Inside = "us", Outside = "outside";
    public WeatherSourceInfo Info { get; } = new(Id, "NWS", [WeatherDomain.Warning]);

    // 仅供测试替换：发出请求并返回正文与状态。
    internal static Func<string, CancellationToken, Task<HttpResult>> Get = (url, token) => WeatherHttp.GetAsync(Id, url, token, request =>
    {
        // 请求上的头取代 WeatherHttp 的默认头（浏览器 UA 与 JSON 的 Accept），已用 HttpClient 实测。
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd("BrimDeck/" + ApplicationVersion.Current);
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/geo+json");
    });

    // 地点是否在美国：有国家代码时按它；没有时按完整名称的最后一级（国家）；都看不出时按坐标：不在美国的大致范围内为 false，
    // 在范围内为 null（由第一次请求的回答决定）。没有国家代码的海外地点（例如用中文搜到的“伦敦”）因此不会被发给 NWS。
    public static bool? InUnitedStates(City city)
    {
        if (city.CountryCode is { Length: > 0 } code) return code.Equals("US", StringComparison.OrdinalIgnoreCase);
        string country = City.SplitLevels(city.Name).LastOrDefault() ?? "";
        if (country is "美国" or "美國" || country.Equals("United States", StringComparison.OrdinalIgnoreCase)
            || country.Equals("United States of America", StringComparison.OrdinalIgnoreCase) || country.Equals("USA", StringComparison.OrdinalIgnoreCase)) return true;
        if (Geo.IsChina(city)) return false;
        return NearUnitedStates(city.Latitude, city.Longitude) ? null : false;
    }

    // 美国的大致范围：本土、阿拉斯加（含跨过 180° 经线的阿留申群岛西段）、夏威夷。范围有意放宽，边上的加拿大、墨西哥城市
    // 落在里面时仍由请求的回答（400）决定；关岛、波多黎各等海外领地不在范围内。
    internal static bool NearUnitedStates(double latitude, double longitude)
        => (latitude is >= 24 and <= 50 && longitude is >= -125.5 and <= -66.5)
        || (latitude is >= 51 and <= 72 && (longitude is >= -180 and <= -129.5 || longitude is >= 172 and <= 180))
        || (latitude is >= 18.5 and <= 22.5 && longitude is >= -161 and <= -154.5);

    public bool CanServe(City city, WeatherSettings settings) => InUnitedStates(city) != false;

    public async Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
    {
        if (!need.Contains(WeatherDomain.Warning) || !CanServe(city, settings)) return null;
        string point = FormattableString.Invariant($"{city.Latitude:0.####},{city.Longitude:0.####}");
        string url = "https://api.weather.gov/alerts/active?point=" + point;
        if (InUnitedStates(city) is null && await PlaceAsync(city, url, token).ConfigureAwait(false) != Inside) return null;
        var warnings = await WeatherCache.GetAsync<List<WarningItem>>(Id, "v3|alerts|" + Site(city), AlertLife, async ct =>
        {
            var result = await Get(url, ct).ConfigureAwait(false);
            return result.Body is not null ? Parse(result.Body) : null;
        }, token).ConfigureAwait(false);
        return warnings is not null ? new WeatherPart { Warnings = warnings } : null;
    }

    private static string Site(City city) => FormattableString.Invariant($"{city.Latitude:0.00},{city.Longitude:0.00}");

    // 没有国家代码的地点：第一次请求的状态决定它在不在范围内，跨重启记在天气缓存里；手动刷新也不重新试探。
    private static async Task<string?> PlaceAsync(City city, string url, CancellationToken token)
    {
        using var scope = WeatherCache.Cached();
        return await WeatherCache.GetAsync<string>(Id, "place|" + Site(city), PlaceLife, async ct =>
        {
            var result = await Get(url, ct).ConfigureAwait(false);
            return result.Status == 400 ? Outside : result.Body is not null && Parse(result.Body) is not null ? Inside : null;
        }, token).ConfigureAwait(false);
    }

    // features[].properties 对应到 WarningItem。文字保持英文原文与原有换行（换行由界面处理）。
    // 等级取 severity 的小写，Unknown 记为 minor；失效时间用 ends（预警本身的结束时间），没有时才用 expires
    // （这条消息的有效期，实测 Wind Advisory 的 expires 是 11:00、ends 是 22:00）。
    // 只收 status 为 Actual 的预警（演习、测试不算），并跳过 messageType 为 Cancel 的撤销消息。
    // 空列表是一次有效回答（当前没有预警）；正文不是这个接口的格式时为 null。
    internal static List<WarningItem>? Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (Json.Get(doc.RootElement, "features") is not { ValueKind: JsonValueKind.Array } features) return null;
            var result = new List<WarningItem>();
            foreach (var feature in features.EnumerateArray())
            {
                if (Json.Get(feature, "properties") is not { ValueKind: JsonValueKind.Object } item) continue;
                if (Json.Text(item, "status") is { } status && !status.Equals("Actual", StringComparison.OrdinalIgnoreCase)) continue;
                if (Json.Text(item, "messageType") is { } kind && kind.Equals("Cancel", StringComparison.OrdinalIgnoreCase)) continue;
                if (Json.Text(item, "urgency") is { Length: > 0 } urgency && urgency.Equals("Past", StringComparison.OrdinalIgnoreCase)) continue;
                string severity = (Json.Text(item, "severity") ?? "").ToLowerInvariant();
                string evt = Json.Text(item, "event") ?? "";
                result.Add(new WarningItem
                {
                    Id = Json.Text(item, "id") ?? "",
                    Title = evt,
                    Type = evt,
                    Text = Json.Text(item, "description") ?? "",
                    Level = severity is "extreme" or "severe" or "moderate" or "minor" ? severity : "minor",
                    Instruction = Json.Text(item, "instruction") ?? "",
                    Sender = Json.Text(item, "senderName") ?? "",
                    IssuedAt = Time(item, "sent"),
                    EffectiveAt = Time(item, "onset") ?? Time(item, "effective"),
                    ExpireTime = Time(item, "ends") ?? Time(item, "expires")
                });
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    private static DateTimeOffset? Time(JsonElement item, string name)
        => Json.Text(item, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
}
