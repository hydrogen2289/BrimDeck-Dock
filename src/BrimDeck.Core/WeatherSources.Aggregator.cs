using System.Globalization;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Core;

// 单源聚合：每个域只请求负责它的那一家（WeatherSources.Owner）；同一次刷新把多个域合并成尽量少的请求。
// “自动”先由 WeatherRoute 按地点换成实际的来源（中国的地点用小米天气，其余用 Open-Meteo）；小米这次没有取到时，
// 这个地点暂停使用小米，本次改用 Open-Meteo 重新取。
// 指定来源缺的字段就留空，不跨源补缺；唯一的例外是和风日预报：国内由中国天气网、
// 国外由 Open-Meteo 的补充通道补齐日期轴缺口。
public static class WeatherAggregator
{
    internal static readonly TimeSpan SourceTimeout = TimeSpan.FromSeconds(15);
    // 时光机（昨天一天）单独计时，不与预警/指数共用 15 秒预算。
    private static readonly TimeSpan HistoryTimeout = TimeSpan.FromSeconds(25);
    // 日预报补充通道的补回结果与来源名：合并时按实际贡献记到页脚来源里。
    private sealed record DailySupplement(List<DayPoint> Days, string Name);

    // 两段式：首屏先取实况/预报/空气/分钟；时光机与和风 v7 重域（预警/指数）放到第二段。
    // progress 在第一段结束后回调一次，界面先画不含历史的版本，历史到了再整体替换。
    public static Task<WeatherSnapshot> FetchAsync(City city, WeatherSettings settings, string sourceId, CancellationToken token, Action<WeatherSnapshot>? progress = null)
        => FetchAsync(city, settings, sourceId, token, progress, TimeProvider.System);

    internal static async Task<WeatherSnapshot> FetchAsync(City city, WeatherSettings settings, string sourceId, CancellationToken token, Action<WeatherSnapshot>? progress, TimeProvider clock)
    {
        // requested 是设置里的来源（快照按它保存），sourceId 是这个地点实际使用的来源。
        string requested = sourceId;
        sourceId = await WeatherRoute.SourceAsync(city, requested, token).ConfigureAwait(false);
        // 每个域在本次刷新里的负责来源；null 表示这个域本次不取数（未选择、来源不支持或不能服务这座城）。
        Dictionary<WeatherDomain, IWeatherSource?> Owners() => Enum.GetValues<WeatherDomain>().ToDictionary(domain => domain, domain => WeatherSources.Owner(domain, city, settings, sourceId));
        var owners = Owners();
        var parts = new Dictionary<string, WeatherPart>(StringComparer.Ordinal);

        await FetchRoundAsync(city, settings, owners, parts, deferred: false, token: token).ConfigureAwait(false);
        if (Fallback(city, requested, sourceId, parts))
        {
            sourceId = WeatherRoute.OpenMeteo;
            owners = Owners();
            parts.Clear();
            await FetchRoundAsync(city, settings, owners, parts, deferred: false, token: token).ConfigureAwait(false);
        }
        if (progress is not null && owners.Any(owner => owner.Value is { } source && IsDeferred(owner.Key, source)))
            progress(Merge(city, requested, sourceId, owners, parts, clock.GetUtcNow()));
        var supplement = LoadDailySupplementAsync();
        var earlierHours = LoadEarlierHoursAsync();
        await FetchRoundAsync(city, settings, owners, parts, deferred: true, token: token).ConfigureAwait(false);
        var dailySupplement = await supplement.ConfigureAwait(false);
        var earlier = await earlierHours.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Merge(city, requested, sourceId, owners, parts, clock.GetUtcNow(), dailySupplement, recordHours: true, earlier: earlier);

        // 和风与小米的逐小时预报从下一小时开始，今天已过去的小时来源不提供：本机没有记全时，用 Open-Meteo 的逐小时
        // （请求带过去 24 小时）补上，只取今天 0 时到当前整点之前、本机缺的那些小时。补到的随这次刷新记进本机历史，
        // 之后的刷新不再请求。
        async Task<List<HourPoint>?> LoadEarlierHoursAsync()
        {
            if (sourceId is not (HeFengSource.Id or XiaomiSource.Id) || owners.GetValueOrDefault(WeatherDomain.Hourly) is null) return null;
            string? zone = city.TimeZoneId ?? parts.Values.Select(part => part.TimeZone).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var instant = clock.GetUtcNow();
            var local = instant.ToOffset(WeatherClock.Offset(zone, city, instant));
            var known = WeatherHourHistory.Read(WeatherHourHistory.Key(city, sourceId));
            var missing = Enumerable.Range(0, local.Hour).Select(hour => HourKey(new DateTimeOffset(local.Year, local.Month, local.Day, hour, 0, 0, local.Offset)))
                .Where(key => !known.TryGetValue(key, out var point) || !point.HasData()).ToHashSet(StringComparer.Ordinal);
            if (missing.Count == 0) return null;
            try
            {
                if (WeatherSources.Find(WeatherRoute.OpenMeteo) is not { } openMeteo) return null;
                var part = await openMeteo.FetchAsync(city, settings, [WeatherDomain.Hourly], token).ConfigureAwait(false);
                return part?.Hours?.Where(hour => missing.Contains(hour.Time) && hour.HasData()).ToList();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        async Task<DailySupplement?> LoadDailySupplementAsync()
        {
            string? zone = city.TimeZoneId ?? parts.Values.Select(part => part.TimeZone).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var instant = clock.GetUtcNow();
            var today = instant.ToOffset(WeatherClock.Offset(zone, city, instant)).Date;
            var days = parts.GetValueOrDefault(sourceId)?.Days;
            bool china = ChinaDailySupplement.Applies(sourceId, city);
            bool overseas = OpenMeteoDailySupplement.Applies(sourceId, city);
            if (!china && !overseas) return null;
            // 两条通道都只在主来源的日级数据有缺口时才发请求；补到的日期同样先过缺口判断。
            if (china ? !ChinaDailySupplement.Missing(days, today) : !OpenMeteoDailySupplement.Missing(days, today)) return null;
            try
            {
                var fetched = china ? await ChinaDailySupplement.FetchAsync(city, today, token).ConfigureAwait(false)
                    : await OpenMeteoDailySupplement.FetchAsync(city, settings, today, token).ConfigureAwait(false);
                return fetched.Count > 0 ? new DailySupplement(fetched, china ? ChinaDailySupplement.Name : OpenMeteoDailySupplement.Name) : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return null; }
        }
    }

    // 时光机与 v7 重域推后到第二段：请求多、返回慢，不该拖住首屏。小米的昨天与预警在同一次请求里，不推后。
    private static bool IsDeferred(WeatherDomain domain, IWeatherSource owner)
        => owner is not XiaomiSource && domain is WeatherDomain.History or WeatherDomain.Warning or WeatherDomain.Indices;

    // “自动”选了小米而小米这次没有给出任何数据（连不上或返回错误）：暂停这个地点的小米，改用 Open-Meteo。
    private static bool Fallback(City city, string requested, string sourceId, Dictionary<string, WeatherPart> parts)
    {
        if (requested != WeatherSettings.AutoSource || sourceId != XiaomiSource.Id || parts.ContainsKey(XiaomiSource.Id)) return false;
        WeatherRoute.Pause(city);
        return true;
    }

    // 后台读取（面板收起时只取在用的几个域）：每个域交给负责它的来源（WeatherSources.Owner），同一来源的域合成一次请求，
    // 结果并成一份。Sources 是实际给出数据的域与来源名称，与快照的 Sources 同样写法。都没有取到时 Part 为 null。
    public static async Task<(WeatherPart? Part, Dictionary<string, string> Sources)> FetchPartAsync(City city, WeatherSettings settings, string sourceId,
        IReadOnlyCollection<WeatherDomain> need, CancellationToken token)
    {
        string requested = sourceId;
        sourceId = await WeatherRoute.SourceAsync(city, requested, token).ConfigureAwait(false);
        var (part, sources, answered) = await ReadAsync(sourceId).ConfigureAwait(false);
        if (requested == WeatherSettings.AutoSource && sourceId == XiaomiSource.Id && answered == false)
        {
            WeatherRoute.Pause(city);
            sourceId = WeatherRoute.OpenMeteo;
            (part, sources, _) = await ReadAsync(sourceId).ConfigureAwait(false);
        }
        if (need.Contains(WeatherDomain.Current)) RecordObserved(city, settings, sourceId, part);
        return (part, sources);

        // answered：交给小米的域有没有取到（没有交给小米时为 null）。
        async Task<(WeatherPart? Part, Dictionary<string, string> Sources, bool? Answered)> ReadAsync(string id)
        {
            var groups = need.Distinct()
                .Select(domain => (Domain: domain, Owner: WeatherSources.Owner(domain, city, settings, id)))
                .Where(pair => pair.Owner is not null)
                .GroupBy(pair => pair.Owner!, pair => pair.Domain).ToList();
            var results = await Task.WhenAll(groups.Select(async group => (Source: group.Key, Domains: group.ToList(), Part: await TryAsync(group.Key, city, settings, group.ToList(), token).ConfigureAwait(false)))).ConfigureAwait(false);
            WeatherPart? merged = null;
            var sources = new Dictionary<string, string>();
            bool? answered = results.Any(result => result.Source is XiaomiSource) ? results.Any(result => result.Source is XiaomiSource && result.Part is not null) : null;
            foreach (var (source, domains, part) in results)
            {
                if (part is null) continue;
                if (merged is null) merged = new WeatherPart();
                string Name(WeatherDomain domain) => part.Credits?.GetValueOrDefault(domain) ?? source.Info.Name;
                if (domains.Contains(WeatherDomain.Current) && part.Current is not null) { merged.Current ??= part.Current; sources[nameof(WeatherDomain.Current)] = Name(WeatherDomain.Current); }
                if (domains.Contains(WeatherDomain.Minutely) && part.Minutes is { Count: > 0 })
                {
                    merged.Minutes ??= part.Minutes; merged.MinuteSummary ??= part.MinuteSummary;
                    sources[nameof(WeatherDomain.Minutely)] = Name(WeatherDomain.Minutely);
                }
                if (domains.Contains(WeatherDomain.Warning) && part.Warnings is not null) { merged.Warnings ??= part.Warnings; sources[nameof(WeatherDomain.Warning)] = Name(WeatherDomain.Warning); }
                merged.TimeZone ??= part.TimeZone;
            }
            return (merged, sources, answered);
        }
    }

    // 一段取数：把本段的域按负责来源归并，每个来源只发一次请求。
    // 两段都落到同一来源时，后一段结果用 Absorb 按字段补齐，避免把前一段的逐时/空气覆盖掉。
    private static async Task FetchRoundAsync(City city, WeatherSettings settings,
        IReadOnlyDictionary<WeatherDomain, IWeatherSource?> owners, Dictionary<string, WeatherPart> parts,
        bool deferred, CancellationToken token)
    {
        // 历史域单独成组（同来源可能出现两次）：各组各自起算超时预算，历史的分批请求不侵占预警/指数的 15 秒。
        var groups = new Dictionary<(IWeatherSource Source, bool History, bool Air), List<WeatherDomain>>();
        foreach (var (domain, owner) in owners)
        {
            if (owner is null || IsDeferred(domain, owner) != deferred) continue;
            if (domain == WeatherDomain.History && owner is OpenMeteoSource && parts.GetValueOrDefault(owner.Info.Id)?.Days is { Count: > 0 }) continue;
            // 小米的各域来自同一次请求，合成一组：分成几组并行时，请求失败后每组都会再请求一次。
            bool alone = owner is not XiaomiSource;
            var key = (owner, alone && domain == WeatherDomain.History, alone && domain == WeatherDomain.Air);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(domain);
        }
        if (groups.Count == 0) return;
        var results = await Task.WhenAll(groups.Select(async pair =>
            (Id: pair.Key.Source.Info.Id, Part: await TryAsync(pair.Key.Source, city, settings, pair.Value, token, pair.Key.History).ConfigureAwait(false)))).ConfigureAwait(false);
        foreach (var (id, part) in results)
        {
            if (part is null) continue;
            if (parts.TryGetValue(id, out var existing)) Absorb(existing, part);
            else parts[id] = part;
        }
    }

    // 同一来源分多次返回时把结果并进同一份：能空位补齐的就补，日级数据按日期合并而不是互相覆盖。
    private static void Absorb(WeatherPart target, WeatherPart extra)
    {
        target.TimeZone ??= extra.TimeZone;
        target.Current ??= extra.Current;
        target.Air ??= extra.Air;
        // Hours from two rounds (the forecast, then yesterday's from the history) are joined, the first round's kept.
        if (target.Hours is { Count: > 0 } first && extra.Hours is { Count: > 0 } more)
            target.Hours = [.. first.Concat(more.Where(hour => !first.Any(k => k.Time == hour.Time)))];
        else target.Hours ??= extra.Hours;
        target.Minutes ??= extra.Minutes;
        target.MinuteSummary ??= extra.MinuteSummary;
        target.Warnings ??= extra.Warnings;
        target.Indices ??= extra.Indices;
        if (extra.Days is not { Count: > 0 } incoming) return;
        if (target.Days is not { Count: > 0 }) { target.Days = incoming; return; }
        var known = target.Days.Select(day => day.Date).ToHashSet(StringComparer.Ordinal);
        var merged = new List<DayPoint>(target.Days);
        merged.AddRange(incoming.Where(day => known.Add(day.Date)));
        target.Days = merged;
    }

    private static async Task<WeatherPart?> TryAsync(IWeatherSource source, City city, WeatherSettings settings, IReadOnlyCollection<WeatherDomain> need, CancellationToken token, bool history = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(history ? HistoryTimeout : SourceTimeout);
        try { return await source.FetchAsync(city, settings, need, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    // 合并：先建立日期轴（昨天 + 今天 + 未来 13 天），再按域把负责来源的数据叠上去。
    // requested：设置里的来源，快照的键用它；sourceId：这个地点实际使用的来源，逐小时历史按它记。
    private static WeatherSnapshot Merge(City city, string requested, string sourceId, IReadOnlyDictionary<WeatherDomain, IWeatherSource?> owners, Dictionary<string, WeatherPart> parts, DateTimeOffset anchor, DailySupplement? supplement = null, bool recordHours = false, List<HourPoint>? earlier = null)
    {
        // 以城市当地日期为中心：查询国外城市时，“今天”不能按用户所在时区算。
        string? zone = city.TimeZoneId ?? parts.Values.Select(part => part.TimeZone).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var localStart = anchor.ToOffset(WeatherClock.Offset(zone, city, anchor));
        var today = localStart.Date;
        var dates = Enumerable.Range(-1, 15).Select(offset => today.AddDays(offset)).ToArray();
        var dayMap = dates.ToDictionary(WeatherClock.DateKey, _ => new DayPoint());
        foreach (var (date, point) in dayMap) point.Date = date;
        var hours = new SortedDictionary<string, HourPoint>(StringComparer.Ordinal);
        var current = new CurrentPart();
        AirPart? air = null;
        var minutes = new List<MinutePoint>();
        var warnings = new List<WarningItem>();
        var indices = new List<IndexItem>();
        string? minuteSummary = null, summary = null;
        var used = new Dictionary<WeatherDomain, List<string>>();
        // 记下这个域的数据来自哪里：来源写明了实际的服务（Credits）时用它，否则用来源的名称。
        WeatherPart? reading = null;
        void Use(WeatherDomain domain, IWeatherSource source)
        {
            if (!used.TryGetValue(domain, out var list)) used[domain] = list = [];
            string name = reading?.Credits?.GetValueOrDefault(domain) ?? source.Info.Name;
            if (!list.Contains(name)) list.Add(name);
        }

        foreach (var domain in Enum.GetValues<WeatherDomain>())
        {
            if (owners[domain] is not { } source) continue;
            if (!parts.TryGetValue(source.Info.Id, out var part)) continue;
            reading = part;
            switch (domain)
            {
                case WeatherDomain.Current:
                    if (part.Current is { } c) { bool any = MergeCurrent(current, c); if (any) Use(domain, source); }
                    break;
                case WeatherDomain.Air:
                    // 空气质量按字段补齐：同一份返回里空位才填，单源聚合不做跨源补缺。
                    if (part.Air is { } a && a.HasData)
                    {
                        air ??= new AirPart();
                        bool any = false;
                        if (air.Aqi is null && a.Aqi is not null) { air.Aqi = a.Aqi; any = true; }
                        // 国际标准 AQI 独立合并：国内来源同给两套时各自落位，快照的 AqiGlobal 才有值。
                        if (air.AqiGlobal is null && a.AqiGlobal is not null) { air.AqiGlobal = a.AqiGlobal; any = true; }
                        if (air.Pm25 is null && a.Pm25 is not null) { air.Pm25 = a.Pm25; any = true; }
                        if (air.Pm10 is null && a.Pm10 is not null) { air.Pm10 = a.Pm10; any = true; }
                        if (air.Level is null && a.Level is not null) { air.Level = a.Level; any = true; }
                        if (air.Text is null && a.Text is not null) { air.Text = a.Text; any = true; }
                        if (air.Standard is null && a.Standard is not null) { air.Standard = a.Standard; any = true; }
                        if (air.Primary is null && a.Primary is not null) { air.Primary = a.Primary; any = true; }
                        if (air.PrimaryName is null && a.PrimaryName is not null) { air.PrimaryName = a.PrimaryName; any = true; }
                        if (air.HealthEffect is null && a.HealthEffect is not null) { air.HealthEffect = a.HealthEffect; any = true; }
                        if (air.HealthGeneral is null && a.HealthGeneral is not null) { air.HealthGeneral = a.HealthGeneral; any = true; }
                        if (air.HealthSensitive is null && a.HealthSensitive is not null) { air.HealthSensitive = a.HealthSensitive; any = true; }
                        // 污染物逐项补齐：排在前面的来源已经给出的项不再覆盖。
                        foreach (var (code, value) in a.Pollutants)
                        {
                            if (!air.Pollutants.TryAdd(code, value)) continue;
                            any = true;
                        }
                        // 空气质量逐时预报按整点键补齐；目前只有和风提供。
                        if (air.HourAqi.Count == 0 && a.HourAqi.Count > 0)
                        {
                            air.HourAqi = a.HourAqi;
                            any = true;
                        }
                        if (any) Use(domain, source);
                    }
                    break;
                case WeatherDomain.Hourly:
                    if (part.Hours is { Count: > 0 } hs) { bool any = false; foreach (var hour in hs) if (!hours.ContainsKey(hour.Time)) { hours[hour.Time] = hour; any = true; } if (any) Use(domain, source); }
                    summary ??= part.Summary;
                    break;
                case WeatherDomain.Minutely:
                    // 覆盖判定同时要求降水量有效：时间点齐全但全缺值（限流空壳）不算覆盖，让聚合器下探其它来源。
                    if (part.Minutes is { Count: > 0 } mins && mins.Any(m => m.Precip is not null)) { minutes.AddRange(mins.Where(m => !minutes.Any(x => x.Time == m.Time))); Use(domain, source); }
                    minuteSummary ??= part.MinuteSummary;
                    break;
                case WeatherDomain.Warning:
                    // 空列表也是一次有效回答（「当前无预警」），同样记来源。
                    if (part.Warnings is { } warns) { warnings.AddRange(warns); Use(domain, source); }
                    break;
                case WeatherDomain.Indices:
                    if (part.Indices is { Count: > 0 } idxs) { indices.AddRange(idxs); Use(domain, source); }
                    break;
                case WeatherDomain.Daily:
                case WeatherDomain.History:
                    if (part.Days is { Count: > 0 } ds)
                    {
                        bool any = false;
                        string todayKey = WeatherClock.DateKey(today);
                        foreach (var day in ds)
                        {
                            // 按日期归属：今天及以后算预报，之前算历史。
                            // 否则先遍历的 Daily 会把历史一起合并掉，History 域永远拿不到数据。
                            if ((string.CompareOrdinal(day.Date, todayKey) < 0) != (domain == WeatherDomain.History)) continue;
                            if (!dayMap.TryGetValue(day.Date, out var target)) continue;
                            if (MergeDay(target, day)) any = true;
                        }
                        if (any) Use(domain, source);
                    }
                    break;
            }
        }

        // 逐时窗口以「当前整点」为起点：当前 + 未来 23 小时，来源给到更远时最多 72 条；昨天 0 时以来已过去的小时另列在 Earlier。
        // Open-Meteo 的逐小时从昨天 0 时起（past_days=1）；和风昨天的小时来自时光机（一天请求一次）；和风要到下一整点才给，先用本地历史兜底（每次成功刷新都把当时的整点数据存进
        // weather/hour-history），本地也没有的今天的小时由 Open-Meteo 补上；都没有就留空（null），界面不画。
        if (supplement is not null)
        {
            bool contributed = false;
            foreach (var day in supplement.Days)
                if (dayMap.TryGetValue(day.Date, out var target))
                    contributed |= MergeDay(target, day);
            if (contributed)
            {
                if (!used.TryGetValue(WeatherDomain.Daily, out var names)) used[WeatherDomain.Daily] = names = [];
                names.Add(supplement.Name);
            }
        }
        var cityKey = WeatherKeys.CacheKey(city, requested);
        var historyKey = WeatherHourHistory.Key(city, sourceId);
        var local = WeatherHourHistory.Read(historyKey);
        if (local.Count == 0) local = WeatherHourHistory.Read(cityKey); // History saved by earlier versions.
        foreach (var (time, point) in local)
            if (!hours.TryGetValue(time, out var fresh) || !fresh.HasData()) hours[time] = point;
        // 今天已过去、本机也没有的小时：Open-Meteo 补上的（LoadEarlierHoursAsync）。
        bool filled = false;
        foreach (var point in earlier ?? [])
            if (!hours.TryGetValue(point.Time, out var fresh) || !fresh.HasData()) { hours[point.Time] = point; filled = true; }
        if (filled)
        {
            if (!used.TryGetValue(WeatherDomain.Hourly, out var names)) used[WeatherDomain.Hourly] = names = [];
            names.Add(OpenMeteoDailySupplement.Name);
        }
        // 字典合并后顺序不保证有序（本地历史与预报源交错插入），先按整点键排好序再找锚点，窗口切片才可靠。
        string nowKey = HourKey(localStart);
        // 当前小时：和风与小米的逐小时从下一整点开始，本机也没有记下这个小时的预报时，用同一来源一小时内的实况补上，
        // 不改用其他来源。实况与逐小时来自不同来源时不补。
        if ((!hours.TryGetValue(nowKey, out var thisHour) || !thisHour.HasData())
            && owners.GetValueOrDefault(WeatherDomain.Current) is { } currentOwner && owners.GetValueOrDefault(WeatherDomain.Hourly) is { } hourlyOwner
            && currentOwner.Info.Id == hourlyOwner.Info.Id && current.ObservedAt is { } observed && (anchor - observed).Duration() <= TimeSpan.FromHours(1)
            && FromCurrent(nowKey, current) is { } observedHour && observedHour.HasData())
            hours[nowKey] = observedHour;
        if (air is not null && air.HourAqi.Count > 0)
            foreach (var hour in hours.Values)
                if (air.HourAqi.TryGetValue(hour.Time, out var aqi)) hour.Aqi = aqi;
        if (recordHours && used.ContainsKey(WeatherDomain.Hourly))
            WeatherHourHistory.Record(historyKey, hours.Values, nowKey);
        // 至少 24 条（当前 + 23 小时）；来源给到更远时延长到 72 条，末尾没有数据的小时不留。
        var hourList = Enumerable.Range(0, 72).Select(offset =>
        {
            var instant = anchor.AddHours(offset);
            string time = HourKey(instant.ToOffset(WeatherClock.Offset(zone, city, instant)));
            return hours.GetValueOrDefault(time) ?? new HourPoint { Time = time };
        }).ToList();
        while (hourList.Count > 24 && !hourList[^1].HasData()) hourList.RemoveAt(hourList.Count - 1);
        // 已经过去的小时：当地昨天 0 时起、当前整点之前，有数据的才列出。
        string midnight = new DateTimeOffset(localStart.Year, localStart.Month, localStart.Day, 0, 0, 0, localStart.Offset).AddDays(-1).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
        var pastHours = hours.Values.Where(hour => string.CompareOrdinal(hour.Time, midnight) >= 0 && string.CompareOrdinal(hour.Time, hourList[0].Time) < 0 && hour.HasData())
            .OrderBy(hour => hour.Time, StringComparer.Ordinal).ToArray();
        // 没有夜间分段的来源（Open-Meteo 等）从逐时窗口当晚 18–23 点补一个夜间天气码，
        foreach (var (date, point) in dayMap)
        {
            if (point.NightCode is not null) continue;
            bool HasNightCode(HourPoint hour) => hour.Time.StartsWith(date, StringComparison.Ordinal)
                && hour.Code.HasValue && int.TryParse(hour.Time.Length >= 13 ? hour.Time.Substring(11, 2) : "", out int hourOfDay) && hourOfDay >= 18;
            var night = hourList.FirstOrDefault(HasNightCode) ?? hours.Values.FirstOrDefault(HasNightCode);
            if (night?.Code is { } code) point.NightCode = code;
        }
        var localNow = localStart.DateTime;
        bool daylight = current.IsDay ?? WeatherPhenomenon.SolarIsDay(city.Latitude, city.Longitude, anchor);
        if (dayMap.TryGetValue(WeatherClock.DateKey(localNow), out var localDay)
            && DateTime.TryParse(localDay.Sunrise, out var sunrise) && DateTime.TryParse(localDay.Sunset, out var sunset)
            && sunrise.Date == localNow.Date && sunset.Date == localNow.Date && sunrise < sunset)
            daylight = localNow >= sunrise && localNow < sunset;
        // 昼夜兜底：来源没给 IsDay 时按当地日出日落推算，写回结构化 Current（快照 IsDay 代理读它）。
        current.IsDay = daylight;
        var snapshot = new WeatherSnapshot
        {
            Name = city.Name,
            CityKey = cityKey,
            Today = WeatherClock.DateKey(today),
            FetchedAt = anchor.ToLocalTime(),
            // 城市时钟：优先用 IANA 时区按当前时刻解析偏移，拿不到时区才按经度估算。
            TimeZoneId = zone ?? "",
            UtcOffsetMinutes = (int)localStart.Offset.TotalMinutes,
            // 结构化对象直接赋值：来源层的 nullable 契约原样带进快照，不再拍平成哨兵数组。
            Current = current,
            Air = air,
            Hours = [.. hourList],
            Earlier = pastHours,
            Days = dates.Select(date => dayMap[WeatherClock.DateKey(date)]).ToArray(),
            Minutes = minutes.OrderBy(m => m.Time, StringComparer.Ordinal).ToArray(),
            MinuteSummary = minuteSummary ?? "",
            Summary = summary ?? "",
            Warnings = [.. warnings],
            Indices = [.. indices],
            Sources = used.ToDictionary(pair => pair.Key.ToString(), pair => string.Join(" + ", pair.Value))
        };
        return snapshot;
    }

    // 空位才写入：来源链靠前的那份数据优先，后面的来源只补空缺。
    private static bool Set<T>(ref T? field, T? value) where T : struct
    {
        if (field is null && value is not null) { field = value; return true; }
        return false;
    }

    // 字符串字段的空位补写，与 Set 同一语义（null 才算空，空串算已填）。
    private static bool FillString(ref string? field, string? value)
    {
        if (field is not null || value is null) return false;
        field = value; return true;
    }

    // 空位才写入：来源链靠前的那份数据优先，后面的来源只补空缺；返回是否补入了任何字段。
    private static bool MergeCurrent(CurrentPart target, CurrentPart source)
    {
        bool any = false;
        target.ObservedAt ??= source.ObservedAt;
        any |= Set(ref target.Temperature, source.Temperature);
        any |= Set(ref target.FeelsLike, source.FeelsLike);
        any |= Set(ref target.Humidity, source.Humidity);
        any |= Set(ref target.WindKmh, source.WindKmh);
        any |= Set(ref target.WindGustKmh, source.WindGustKmh);
        any |= Set(ref target.WindDirDeg, source.WindDirDeg);
        any |= Set(ref target.PressureHpa, source.PressureHpa);
        any |= Set(ref target.VisibilityKm, source.VisibilityKm);
        any |= Set(ref target.DewPointC, source.DewPointC);
        any |= Set(ref target.Uv, source.Uv);
        any |= Set(ref target.CloudPercent, source.CloudPercent);
        any |= Set(ref target.PrecipMm, source.PrecipMm);
        any |= Set(ref target.Code, source.Code);
        any |= Set(ref target.IsDay, source.IsDay);
        any |= Set<int>(ref target.WindScale, source.WindScale);
        any |= Set(ref target.PrecipRateMmH, source.PrecipRateMmH);
        any |= FillString(ref target.WindDir, source.WindDir);
        any |= FillString(ref target.PrecipType, source.PrecipType);
        any |= FillString(ref target.Condition, source.Condition);
        return any;
    }

    private static bool MergeDay(DayPoint target, DayPoint source)
    {
        bool any = false;
        // 每条 `Set`/`FillString` 都要执行，所以用非短路的 `|` 串联：换成 `||` 会在第一个成功字段处
        // 短路，导致该来源后续的字段（如 solarNoon）补不进来。
        any |= Set<int>(ref target.Code, source.Code) | FillString(ref target.Condition, source.Condition);
        any |= Set<double>(ref target.HighC, source.HighC) | Set<double>(ref target.FeelsHighC, source.FeelsHighC);
        any |= Set<double>(ref target.LowC, source.LowC) | Set<double>(ref target.FeelsLowC, source.FeelsLowC);
        any |= Set<int>(ref target.RainProb, source.RainProb) | Set<double>(ref target.PrecipMm, source.PrecipMm);
        any |= Set<double>(ref target.UvMax, source.UvMax);
        any |= Set<double>(ref target.WindMaxKmh, source.WindMaxKmh) | Set<double>(ref target.GustMaxKmh, source.GustMaxKmh)
            | Set<double>(ref target.WindDirDeg, source.WindDirDeg) | FillString(ref target.WindDir, source.WindDir);
        any |= Set<int>(ref target.Humidity, source.Humidity);
        any |= Set<double>(ref target.PressureHpa, source.PressureHpa);
        // 天文（日升日落、月升月落、月相）随每日预报一起返回，是 Daily 的普通字段。
        any |= FillString(ref target.Sunrise, source.Sunrise) | FillString(ref target.Sunset, source.Sunset);
        // 太阳正午、月过中天：和风 astro 独有的天文轨道峰值，同为 Daily 字段。
        any |= FillString(ref target.SolarNoon, source.SolarNoon);
        any |= FillString(ref target.MoonTransit, source.MoonTransit);
        any |= FillString(ref target.Moonrise, source.Moonrise) | FillString(ref target.Moonset, source.Moonset)
            | FillString(ref target.MoonPhase, source.MoonPhase);
        // 日均温与白天云量：和风独有（Open-Meteo daily 不返回这两项）。
        any |= Set<double>(ref target.AvgTempC, source.AvgTempC);
        any |= Set<int>(ref target.Aqi, source.Aqi);
        any |= Set<double>(ref target.CloudPercent, source.CloudPercent);
        // 夜间分段：夜间天气/湿度/风/降水/云量，缺哪项补哪项。
        any |= Set<int>(ref target.NightCode, source.NightCode) | FillString(ref target.NightCondition, source.NightCondition);
        any |= Set<int>(ref target.NightHumidity, source.NightHumidity);
        any |= Set<double>(ref target.NightWindMaxKmh, source.NightWindMaxKmh) | Set<double>(ref target.NightGustMaxKmh, source.NightGustMaxKmh)
            | Set<double>(ref target.NightWindDirDeg, source.NightWindDirDeg) | FillString(ref target.NightWindDir, source.NightWindDir);
        any |= Set<double>(ref target.NightPrecipMm, source.NightPrecipMm) | Set<int>(ref target.NightRainProb, source.NightRainProb);
        any |= Set<double>(ref target.NightCloudPercent, source.NightCloudPercent);
        return any;
    }

    // 天气页面不显示时，后台照常读取实况（岛上的温度、提醒），不取逐小时。和风与小米的逐小时不含当前小时，
    // 所以把这次读到的实况（同一来源、一小时内）记成当前小时，本机历史已有这个小时的数据时不替换。之后打开天气页面，
    // 收起期间的小时用的仍是这家来源的数据。整点按城市当地时钟算，不另发请求。
    private static void RecordObserved(City city, WeatherSettings settings, string sourceId, WeatherPart? part)
    {
        if (sourceId is not (HeFengSource.Id or XiaomiSource.Id) || part?.Current is not { ObservedAt: { } observed } current) return;
        if (WeatherSources.Owner(WeatherDomain.Current, city, settings, sourceId)?.Info.Id != sourceId
            || WeatherSources.Owner(WeatherDomain.Hourly, city, settings, sourceId)?.Info.Id != sourceId) return;
        var now = DateTimeOffset.UtcNow;
        if ((now - observed).Duration() > TimeSpan.FromHours(1)) return;
        string hour = HourKey(now.ToOffset(WeatherClock.Offset(city.TimeZoneId ?? part.TimeZone, city, now)));
        try { WeatherHourHistory.Fill(WeatherHourHistory.Key(city, sourceId), FromCurrent(hour, current), hour); }
        catch { }
    }

    // 实况换成当前小时的一项：只搬两边都有的字段。
    private static HourPoint FromCurrent(string time, CurrentPart current) => new()
    {
        Time = time,
        Temperature = current.Temperature,
        FeelsLike = current.FeelsLike,
        Humidity = current.Humidity,
        Code = current.Code,
        PrecipMm = current.PrecipMm,
        WindKmh = current.WindKmh,
        WindGustKmh = current.WindGustKmh,
        WindDirDeg = current.WindDirDeg,
        PressureHpa = current.PressureHpa,
        Uv = current.Uv,
        DewPointC = current.DewPointC,
        CloudPercent = current.CloudPercent,
        VisibilityKm = current.VisibilityKm,
    };
    // 整点键：与 HourPoint.Time 同一格式（yyyy-MM-ddTHH:mm，当地时钟），可直接做字符串比较。
    private static string HourKey(DateTimeOffset at)
        => new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour, 0, 0, at.Offset).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
}
