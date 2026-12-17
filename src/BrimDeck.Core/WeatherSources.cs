using BrimDeck.Core;

namespace BrimDeck.Core;

// 来源注册表与能力接口。实现按主题拆分在同目录：
//   WeatherSources.Models.cs     传输模型（来源与聚合层的数据契约）
//   WeatherSources.Aggregator.cs 按域取数并合并成 WeatherSnapshot
//   WeatherSources.OpenMeteo.cs / WeatherSources.HeFeng.cs   可选来源实现
//   WeatherSources.Xiaomi.cs                                 小米天气、中国天气网格点实况，以及“自动”时按地点选来源（WeatherRoute）
//   WeatherSources.OpenMeteoMinutes.cs                       Open-Meteo 区域模型的每 15 分钟降水
//   WeatherSources.Nws.cs                                    美国国家气象局的预警（不可选，美国的地点自动使用）
//   和风日预报的国内/国外补充通道写在 HeFeng.cs 尾部（非可选来源，不进 WeatherSources.All）
//   HeFengMonitor.cs                                         和风实况连通性状态
//   WeatherSources.Tools.cs                                  Geo / WeatherCodes / WeatherClock / Json 工具
// WeatherDomain 与 WeatherSettings 定义在 BrimDeck.Core：它们是 settings.json 的一部分。

public sealed record WeatherSourceInfo(string Id, string Name, WeatherDomain[] Domains);

public interface IWeatherSource
{
    WeatherSourceInfo Info { get; }
    bool CanServe(City city, WeatherSettings settings);
    // need 是本次真正缺的域：来源只请求覆盖这些域的接口，不必为一个日升日落把逐时和空气一起拉回来。
    Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token);
}

// 来源集合与查询入口。
public static class WeatherSources
{
    public static readonly IWeatherSource[] All =
    [
        new OpenMeteoSource(), new HeFengSource(), new XiaomiSource()
    ];
    // 美国的预警：不在设置里供选择，美国的地点由 Owner 自动交给它。
    public static readonly IWeatherSource Nws = new NwsSource();
    // “自动”：取数时由 WeatherRoute 按地点换成实际的来源。
    public static readonly IWeatherSource Auto = new AutoSource();
    public static IWeatherSource? Find(string id) => All.FirstOrDefault(s => s.Info.Id == id) ?? (id == Nws.Info.Id ? Nws : id == Auto.Info.Id ? Auto : null);
    public static string Name(string id) => Find(id)?.Info.Name ?? id;

    // 一个域由哪一家来源负责。通常是用户选定的那一家（它支持这个域、能服务这座城市）；两处例外：
    // - 预警：美国的地点用美国国家气象局；国家不明时，选定的来源本身不提供预警才交给它（它对美国以外的坐标返回 400，见 NwsSource）。
    // - 分钟降水：和风只有中国的分钟降水（海外返回 400），海外的地点改用 Open-Meteo 区域模型的每 15 分钟降水。
    // 不负责时返回 null，这个域本次不取数。
    public static IWeatherSource? Owner(WeatherDomain domain, City city, WeatherSettings settings, string sourceId)
    {
        var chosen = Find(sourceId);
        bool serves = chosen is not null && chosen.Info.Domains.Contains(domain) && chosen.CanServe(city, settings);
        if (domain == WeatherDomain.Warning && NwsSource.InUnitedStates(city) is { } us)
            return us ? Nws : serves ? chosen : null;
        if (domain == WeatherDomain.Warning && !serves)
            return Nws.CanServe(city, settings) ? Nws : null;
        if (domain == WeatherDomain.Minutely && chosen is HeFengSource && !Geo.IsChina(city))
            return All.OfType<OpenMeteoSource>().FirstOrDefault();
        return serves ? chosen : null;
    }
}

// “自动”本身不取数：聚合器先用 WeatherRoute 换成这个地点实际要用的来源。直接调用时同样先换再转交。
public sealed class AutoSource : IWeatherSource
{
    public WeatherSourceInfo Info => new(WeatherSettings.AutoSource, Loc.T("自动", "Automatic"), Enum.GetValues<WeatherDomain>());
    public bool CanServe(City city, WeatherSettings settings) => true;
    public async Task<WeatherPart?> FetchAsync(City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
        => (await WeatherAggregator.FetchPartAsync(city, settings, Info.Id, need, token)).Part;
}
