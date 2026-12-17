using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrimDeck.Core;
namespace BrimDeck;
// 数据层：天气取数入口、自动定位的名称、快照落盘与逐时本地历史
internal static class WeatherData
{
    internal sealed class State
    {
        private readonly Func<DeckSettings> _settings;
        internal State(Func<DeckSettings> settings) { _settings = settings; }
        public List<City> Cities { get => _settings().WeatherCities; set => _settings().WeatherCities = value; }
        public int Selected { get => _settings().WeatherSelected; set => _settings().WeatherSelected = value; }
        public WeatherSettings Schedule { get => _settings().Weather; set => _settings().Weather = value; }
        public bool TrySnapshot(string key, out WeatherSnapshot snapshot) => TryReadSnapshot(key, out snapshot);
        // 自动定位指针：最近一次定位到的实际城市键。快照一律按真实城市键存（定位映射选择的城市/区），
        // "auto" 只作指向，供重启后免定位直接命中缓存、设置页「当前位置」行取数。

        public string AutoKey { get => _autoKey.EndsWith("|" + Schedule.SourceFor(null), StringComparison.Ordinal) ? _autoKey : ""; }
        public City? LocatedCity { get; set; }
        public string DisplayAutoKey => LocatedCity is { } city ? CacheKey(city, Schedule.SourceFor(null)) : AutoKey;
        public string KeyFor(City city) => CacheKey(city, Schedule.SourceFor(city));
    }
    private sealed class SnapshotFile { public string Key {get;set;}=""; public WeatherSnapshot? Value {get;set;} }
    // 快照持有结构化 nullable 对象：CurrentPart/DayPoint 用 public 字段（合并时 ref 写入），必须 IncludeFields 才会落盘。
    // 缺字段是 null，WhenWritingNull 直接不写；缩进让缓存可读。
    private static readonly JsonSerializerOptions WeatherJson=new() {WriteIndented=true,IncludeFields=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,NumberHandling=System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull};
    // 已落盘的快照时间：同一条数据没有更新就不再重复写盘，刷新一座城只碰一个文件。
    private static readonly object SnapLock=new();
    private static readonly object WriteLock=new();
    private static Task _diskWrites=Task.CompletedTask;
    private static readonly Dictionary<string,DateTimeOffset> Written=new(StringComparer.Ordinal);
    private static readonly Dictionary<string, WeatherSnapshot> Snapshots = new(StringComparer.Ordinal);
    private static string _autoKey = "";
    private static int _started;
    // 进程内只做一次：清理过期缓存条目、恢复当日请求计数。
    private static void Start()
    {
        if(Interlocked.Exchange(ref _started,1)==1)return;
        WeatherFiles.Ensure(WeatherFiles.Snapshots);
        WeatherCache.Prune(TimeSpan.FromDays(14));
        RequestGate.Restore();
        // 自动定位指针（weather/auto.json，与快照分开放，避免混进快照枚举）：
        // 快照都按真实城市键存，"auto" 只是映射，重启后靠它免定位命中缓存。
        try
        {
            string pointer=Path.Combine(WeatherFiles.Root,"weather","auto.json");
            if(File.Exists(pointer)&&JsonSerializer.Deserialize<SnapshotFile>(File.ReadAllText(pointer),WeatherJson) is { Key.Length:>0 } entry)_autoKey=entry.Key;
        }
        catch { }
    }
    internal static State Load(Func<DeckSettings> settings)
    {
        Start();
        return new State(settings);
    }
    internal static bool TryReadSnapshot(string key, out WeatherSnapshot snapshot)
    {
        lock (SnapLock)
        {
            if (Snapshots.TryGetValue(key, out snapshot!)) return true;
            if (key.Length == 0) return false;
            try
            {
                var path = Path.Combine(WeatherFiles.Snapshots, WeatherFiles.Name(key, ".json"));
                if (!File.Exists(path)) return false;
                var entry = JsonSerializer.Deserialize<SnapshotFile>(File.ReadAllText(path), WeatherJson);
                if (entry?.Key != key || entry.Value is null) return false;
                snapshot = entry.Value;
                snapshot.CityKey = key;
                Snapshots[key] = snapshot;
                Written[key] = snapshot.FetchedAt;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
        }
    }

    internal static void ReleaseCachedSnapshots(string? keepKey = null)
    {
        lock (SnapLock)
        {
            if (keepKey is { Length: > 0 } && Snapshots.TryGetValue(keepKey, out var kept))
            {
                Written.TryGetValue(keepKey, out var writtenAt);
                Snapshots.Clear();
                Written.Clear();
                Snapshots[keepKey] = kept;
                if (writtenAt != default) Written[keepKey] = writtenAt;
                return;
            }
            Snapshots.Clear();
            Written.Clear();
        }
    }

    internal static string ActiveCityKey(DeckSettings settings)
    {
        Start();
        var city = settings.WeatherCities.ElementAtOrDefault(settings.WeatherSelected);
        if (city is not null) return CacheKey(city, settings.Weather.SourceFor(city));
        if (!settings.Weather.UseLocation) return "";
        string suffix = "|" + settings.Weather.SourceFor(null);
        return _autoKey.EndsWith(suffix, StringComparison.Ordinal) ? _autoKey : "";
    }

    internal static bool TryReadActiveSnapshot(DeckSettings settings, out WeatherSnapshot snapshot)
    {
        string key = ActiveCityKey(settings);
        if (key.Length > 0 && TryReadSnapshot(key, out snapshot)) return true;
        snapshot = null!;
        return false;
    }

    internal static void PrewarmSnapshotAsync(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        lock (SnapLock) { if (Snapshots.ContainsKey(key)) return; }
        ThreadPool.QueueUserWorkItem(_ => { TryReadSnapshot(key, out WeatherSnapshot _); });
    }
    internal static void SaveSnapshot(string key,WeatherSnapshot snapshot,string? autoKey=null)
    {
        bool writeSnapshot;
        lock(SnapLock)
        {
            TryReadSnapshot(key, out var previous);
            if (previous is not null && previous.FetchedAt > snapshot.FetchedAt) return;
            Snapshots[key] = snapshot;
            writeSnapshot = !Written.TryGetValue(key, out var at) || at != snapshot.FetchedAt || !ReferenceEquals(previous, snapshot);
            if (writeSnapshot) Written[key] = snapshot.FetchedAt;
            if (autoKey is { Length: > 0 }) _autoKey = autoKey;
        }
        if (!writeSnapshot && autoKey is not { Length: > 0 }) return;
        string snapRoot = WeatherFiles.Snapshots, dataRoot = WeatherFiles.Root;
        lock (WriteLock)
        {
            _diskWrites = _diskWrites.ContinueWith(_ =>
            {
                if (writeSnapshot)
                {
                    if (!WeatherFiles.WriteAtomic(Path.Combine(snapRoot, WeatherFiles.Name(key, ".json")),
                        JsonSerializer.Serialize(new SnapshotFile { Key = key, Value = snapshot }, WeatherJson)))
                    {
                        lock (SnapLock)
                        {
                            if (Written.TryGetValue(key, out var cur) && cur == snapshot.FetchedAt) Written.Remove(key);
                        }
                    }
                }
                if (autoKey is { Length: > 0 })
                    WeatherFiles.WriteAtomic(Path.Combine(dataRoot, "weather", "auto.json"),
                        JsonSerializer.Serialize(new SnapshotFile { Key = autoKey }, WeatherJson));
                RequestGate.Flush();
            }, TaskScheduler.Default);
        }
    }
    // How the last location was found: by Windows (its own position) or from the network address only.
    internal static bool LocatedByWindows { get; private set; }
    // Nothing is fetched or located (the README renderer's timing scenes, which must not reach the network).
    internal static bool Offline { get; set; }
    // Whether a location was found since BrimDeck started (LocatedByWindows says nothing before).
    internal static bool Located { get; private set; }
    // Each locating keeps its own Windows position; the result and how it was found are set together, so two at once (the page
    // and the background reading) cannot pair one's place with the other's way.
    internal static async Task<City?> LocateAsync(WeatherSettings settings, CancellationToken token)
    {
        WindowsLocation.Fix? fix = null;
        try { fix = await WindowsLocation.PositionAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }
        City? city;
        if (fix is { } at)
        {
            // Windows' position is kept; only its name is looked up. Without a name it is still the place the weather is for.
            City? named = null;
            try { named = await NameAtAsync(at.Latitude, at.Longitude, at.District, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { }
            city = (named ?? new City("当前位置", 0, 0)) with { Latitude = at.Latitude, Longitude = at.Longitude };
        }
        else city = await ByAddressAsync(token).ConfigureAwait(false);
        if (city is not null)
        {
            LocatedByWindows = fix is { } used && used.Source != Windows.Devices.Geolocation.PositionSource.IPAddress;
            Located = true;
        }
        return city;
    }

    // The name of a position, each part from one answer of one service and never from a name searched for (the network address's
    // city name searched for found a village of that name, and "温州市 新北" was shown). BigDataCloud says the country. In the
    // mainland the place is Xiaomi's county, with its China Weather number; its full names ("余杭区", "杭州市") are BigDataCloud's
    // where they are the same places, else from Xiaomi's search for the county; a street ("五常街道") only from BigDataCloud, only
    // when the position is close enough and both services name the same county. Abroad: the city, its state and its country, in
    // the app's language and in simplified characters ("西雅图 · 华盛顿州 · 美国"). precise: the position is good to the district
    // (else the name goes only to the city). Kept by the position to about 100 m (1 km for a city): a day, but a name made while a
    // service failed (a place in the mainland without Xiaomi's number, names still without their endings) only half an hour.
    internal static async Task<City?> NameAtAsync(double latitude, double longitude, bool precise, CancellationToken token)
    {
        string key = (precise ? FormattableString.Invariant($"{latitude:0.000},{longitude:0.000}|street") : FormattableString.Invariant($"{latitude:0.00},{longitude:0.00}|city"))
            + "|" + (Loc.IsEnglish ? "en" : "zh") + "|2";
        async Task<Named?> Fetch(CancellationToken ct)
        {
            var answer = await WeatherHttp.GetAsync(PlaceSearch.BigDataCloudSource, PlaceSearch.BigDataCloudReverse(latitude, longitude, Loc.IsEnglish), ct, null, 8).ConfigureAwait(false);
            var located = PlaceSearch.ParseBigDataCloud(answer.Body);
            if (located is null || located.CountryCode == "CN")
            {
                var reverse = await WeatherHttp.GetAsync(PlaceSearch.XiaomiSource, PlaceSearch.XiaomiReverse(latitude, longitude), ct, null, 8).ConfigureAwait(false);
                if (PlaceSearch.ParseXiaomi(reverse.Body).FirstOrDefault() is { InChina: true } county)
                {
                    var (city, whole) = await MainlandAsync(county, located, precise, latitude, longitude, ct).ConfigureAwait(false);
                    return new Named(city, whole, DateTimeOffset.Now);
                }
                if (located is null) return null;
                // Xiaomi did not answer: BigDataCloud's own names, without the number (the weather source looks it up by the position).
                if (reverse.Body is null)
                    return new Named(new City(City.Compose([.. PlaceSearch.MainlandNames(located, precise), "中国"]), latitude, longitude) { CountryCode = "CN" }, false, DateTimeOffset.Now);
                if (located.CountryCode == "CN")
                    return new Named(new City(City.Compose([.. PlaceSearch.MainlandNames(located, precise), "中国"]), latitude, longitude) { CountryCode = "CN" }, true, DateTimeOffset.Now);
            }
            return new Named(new City(PlaceSearch.AbroadName(located), latitude, longitude) { CountryCode = located.CountryCode }, true, DateTimeOffset.Now);
        }
        var named = await WeatherCache.GetAsync<Named>("place", key, TimeSpan.FromDays(1), Fetch, token).ConfigureAwait(false);
        if (named is { Whole: false } && DateTimeOffset.Now - named.At > TimeSpan.FromMinutes(30))
            using (WeatherCache.Fresh()) named = await WeatherCache.GetAsync<Named>("place", key, TimeSpan.FromDays(1), Fetch, token).ConfigureAwait(false) ?? named;
        return named?.City;
    }

    // A name of a position as kept: whether every service answered, and when it was made.
    private sealed record Named(City? City, bool Whole, DateTimeOffset At);

    // A place in the mainland from Xiaomi's place at the position ("余杭｜杭州, 浙江, 中国": names without their endings), and whether
    // its names are whole (else the county's own search failed and the endings are missing).
    private static async Task<(City City, bool Whole)> MainlandAsync(Place place, PlaceSearch.Located? located, bool precise, double latitude, double longitude, CancellationToken token)
    {
        var names = PlaceSearch.MainlandNames(place, located, precise);
        if (names.Unsure && place.Code.Length == 9 && await PlaceFinder.Shared.CountyAsync(place.Code, place.Name, token).ConfigureAwait(false) is { } known)
            names = PlaceSearch.MainlandNames(known, located, precise);
        return (new City(City.Compose([.. names.Levels, "中国"]), latitude, longitude, place.Code) { CountryCode = "CN" }, !names.Unsure);
    }

    // Without Windows' position, the network address: China Weather's own first (a mainland user behind a proxy abroad is placed
    // where they are, not at the proxy), its city found in Xiaomi's search by its number for the position and the full name; else
    // ipwho.is, named by BigDataCloud, else by the names ipwho.is gave with the position. Only to the city.
    private static async Task<City?> ByAddressAsync(CancellationToken token)
    {
        try
        {
            var mainland = await WeatherHttp.GetAsync(PlaceSearch.IpSource, PlaceSearch.WeatherCnIp, token, PlaceSearch.WeatherCnHeaders, 8).ConfigureAwait(false);
            if (PlaceSearch.ParseIp(mainland.Body) is { } address)
            {
                if (await PlaceFinder.Shared.CityAsync(address.Code, address.City, token).ConfigureAwait(false) is { } city) return city.ToCity();
            }
            var world = await WeatherHttp.GetAsync(PlaceSearch.IpSource, PlaceSearch.WorldIp, token, null, 8).ConfigureAwait(false);
            if (world.Body is not { Length: > 0 } body) return null;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (Json.Number(root, "latitude") is not { } lat || Json.Number(root, "longitude") is not { } lon) return null;
            string? zone = Json.Get(root, "timezone") is { } tz ? Json.Text(tz, "id") : null, code = Json.Text(root, "country_code");
            City? named = null;
            try { named = await NameAtAsync(lat, lon, false, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { }
            if (named is not null) return named with { TimeZoneId = zone };
            string name = City.Compose(Json.Text(root, "city"), Json.Text(root, "region"), Json.Text(root, "country"));
            return new City(name.Length > 0 ? name : "当前位置", lat, lon) { CountryCode = code, TimeZoneId = zone };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }
    // 天气聚合入口：当前、逐时、逐日（含昨天）、日升日落与空气质量由 WeatherAggregator 统一拼装。
    // Fresh：这一次取到了新数据；为 false 时返回的是同城上次成功的快照（或空快照），界面据此显示“更新失败”。
    // 这一轮全部退回过期缓存时也算失败，快照的 FetchedAt 改为那份缓存的时间。
    internal static string CacheKey(City city, string sourceId) => WeatherKeys.CacheKey(city, sourceId);
    internal static async Task<(WeatherSnapshot Snapshot, bool Fresh)> CurrentAsync(City city, WeatherSettings schedule, string sourceId, CancellationToken token, Action<WeatherSnapshot>? progress = null)
    {
        WeatherSnapshot snapshot;
        WeatherCache.Outcome outcome;
        using (WeatherCache.Watch(out outcome))
            snapshot = await WeatherAggregator.FetchAsync(city, schedule, sourceId, token, progress is null ? null : partial =>
            {
                token.ThrowIfCancellationRequested();
                WeatherLive.FromDetails(city, sourceId, partial);
                progress(partial);
            });
        token.ThrowIfCancellationRequested();
        if (System.Windows.Application.Current is App app) WeatherNotices.Check(app, city, snapshot);
        bool fresh = HasWeather(snapshot) && !outcome.Failed;
        if (HasWeather(snapshot))
        {
            // Not new: the data is as old as the newest outdated copy that stood in, else as the snapshot shown before.
            if (!fresh) snapshot.FetchedAt = outcome.OutdatedAt?.ToLocalTime() ?? (TryReadSnapshot(CacheKey(city, sourceId), out var before) ? before.FetchedAt : snapshot.FetchedAt);
            if (fresh) WeatherLive.FromDetails(city, sourceId, snapshot);
            return (snapshot, fresh);
        }
        // 预警返回有效空列表也是成功，但不能因此把同城上次成功的实况/预报当成缺测覆盖掉。
        if (TryReadSnapshot(CacheKey(city, sourceId), out var cached))
        {
            if (snapshot.Sources.ContainsKey("Warning") || snapshot.Sources.ContainsKey("Indices"))
            {
                cached = cached.ShallowCopy();
                if (snapshot.Sources.ContainsKey("Warning")) cached.Warnings = [.. snapshot.Warnings];
                if (snapshot.Sources.ContainsKey("Indices")) cached.Indices = [.. snapshot.Indices];
                cached.Sources = new Dictionary<string, string>(cached.Sources, StringComparer.Ordinal);
                foreach (var (domain, source) in snapshot.Sources) cached.Sources[domain] = source;
            }
            return (cached, false);
        }
        return (snapshot, false);
    }

    // 只有天气相关域的成功才算一次可用取数；只有预警/指数成功时回退同城缓存的天气。
    internal static bool HasWeather(WeatherSnapshot snapshot)
        => snapshot.Temperature is { } t && double.IsFinite(t) || snapshot.Sources.Keys.Any(domain =>
            domain is "Current" or "Hourly" or "Daily" or "Air" or "History" or "Minutely");
}
