using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BrimDeck.Core;

// What a place found by a search is. Abroad: a place outside China, whose kind is shown as its country. Province: a province or
// autonomous region, not added itself; its cities are listed under it.
public enum PlaceKind { City, County, Street, Town, Village, Abroad, Province }

// A place found by the city search, in the language its source gives: its full name ("东莞市", "余杭区", "五常街道", "London"), the
// levels above it (in China from the largest, "浙江省", "杭州市", "余杭区"; abroad the state or province), its country, what it
// is and where it lies. Code: China Weather's number of the place ("101210106", a town's "101210106015"); CountyCode: its county's
// (a town's first nine digits) and CountyName the county as China Weather writes it ("余杭"). A town found only by China Weather
// has no position until its county is looked up (PlaceFinder.ResolveAsync).
public sealed record Place(string Name, string[] Above, string Country, PlaceKind Kind, double? Latitude, double? Longitude,
    string Code = "", string CountyCode = "", string CountyName = "", string? CountryCode = null, string? TimeZone = null)
{
    public bool InChina => PlaceSearch.InChina(Country);

    // The levels above as one line, in the language of the names: in Chinese from the largest, "浙江省 · 杭州市 · 余杭区"; in
    // English from the smallest, with commas, "Hangzhou, Zhejiang".
    public string AboveLine => Above.Any(PlaceSearch.Chinese) ? string.Join(City.Separator, Above) : string.Join(", ", Above.Reverse());

    // The saved city: the name and the levels above it from the smallest, then the country ("五常街道 · 余杭区 · 杭州市 · 浙江省 · 中国").
    // In China its number goes with it (a town's county's: the forecasts are the county's).
    public City ToCity()
    {
        string name = City.Compose([Name, .. Above.Reverse(), Country]);
        if (!InChina) return new City(name, Latitude ?? 0, Longitude ?? 0) { CountryCode = CountryCode, TimeZoneId = TimeZone };
        string region = Above.FirstOrDefault() ?? "";
        var (code, zone) = region.StartsWith("香港", StringComparison.Ordinal) ? ("HK", "Asia/Hong_Kong")
            : region.StartsWith("澳门", StringComparison.Ordinal) ? ("MO", "Asia/Macau")
            : region.StartsWith("台湾", StringComparison.Ordinal) ? ("TW", "Asia/Taipei") : ("CN", (string?)null);
        return new City(name, Latitude ?? 0, Longitude ?? 0, Code.Length == 9 ? Code : CountyCode) { CountryCode = code, TimeZoneId = zone };
    }
}

// What one search shows: the places that answer the words typed (the first chosen from the start), and under a line the level
// below the first (a city's districts and counties, a county's towns and streets).
public sealed record PlaceResults(List<Place> Places, List<Place> Below)
{
    public static readonly PlaceResults None = new([], []);
}

// The places found for some words, or that the search could not be made (a service refused, paused or did not answer).
public sealed record PlaceAnswer(PlaceResults Results, bool Unavailable)
{
    public static readonly PlaceAnswer Failed = new(PlaceResults.None, true);
}

// The services' addresses and what their answers mean. None of the services is asked for anything about the user: the requests
// carry the words typed or a position, and the app's generic User-Agent (WeatherHttp). Xiaomi's and China Weather's services are
// not published APIs; their addresses and fixed parameters are kept here, together.
public static class PlaceSearch
{
    public const string XiaomiSource = "xiaomi-place", WeatherCnSource = "weathercn-place", OpenMeteoSource = "openmeteo-place", BigDataCloudSource = "bigdatacloud", IpSource = "place-ip";
    public static string XiaomiSearch(string name, bool english) => "https://weatherapi.market.xiaomi.com/wtr-v3/location/city/search?name=" + Uri.EscapeDataString(name) + "&locale=" + (english ? "en_us" : "zh_cn");
    public static string XiaomiReverse(double latitude, double longitude) => FormattableString.Invariant($"https://weatherapi.market.xiaomi.com/wtr-v3/location/city/geo?latitude={latitude:0.####}&longitude={longitude:0.####}&locale=zh_cn");
    public static string WeatherCnSearch(string name) => "https://toy1.weather.com.cn/search?cityname=" + Uri.EscapeDataString(name);
    // China Weather's list of the mainland's places by province, city and county, the one its own pages load.
    public const string WeatherCnRegions = "https://j.i8tq.com/weather2020/search/city.js";
    public static string OpenMeteoSearch(string name) => "https://geocoding-api.open-meteo.com/v1/search?count=10&format=json&language=en&name=" + Uri.EscapeDataString(name);
    public static string BigDataCloudReverse(double latitude, double longitude, bool english) => FormattableString.Invariant($"https://api.bigdatacloud.net/data/reverse-geocode-client?latitude={latitude:0.####}&longitude={longitude:0.####}&localityLanguage={(english ? "en" : "zh")}");
    public const string WeatherCnIp = "https://wgeo.weather.com.cn/ip/";
    public const string WorldIp = "https://ipwho.is/?lang=en";
    // China Weather answers only what looks like its own pages asking.
    public static void WeatherCnHeaders(HttpRequestMessage request) => request.Headers.Referrer = new Uri("https://www.weather.com.cn/");

    // Words with a Chinese character are searched in China's services; Latin words in Open-Meteo's place names.
    public static bool Chinese(string text) => text.Any(ch => ch is >= '㐀' and <= '鿿');

    public static bool InChina(string country) => country is "中国" or "China";

    // The endings of China's administrative names, the longest first. A town or street of China Weather's that ends in none
    // (a scenic spot, an industrial park, a forestry bureau) is not a place to add.
    private static readonly string[] Suffixes = ["特别行政区", "自治州", "自治县", "自治旗", "街道", "地区", "苏木", "市", "区", "县", "旗", "盟", "镇", "乡", "村"];
    public static bool HasSuffix(string text) => Suffixes.Any(suffix => text.EndsWith(suffix, StringComparison.Ordinal));

    // A province, region or municipality by its full name: "浙江" → "浙江省", "广西" → "广西壮族自治区".
    public static string Province(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || !Chinese(name) || name.EndsWith('省') || name.EndsWith("自治区", StringComparison.Ordinal) || name.EndsWith("行政区", StringComparison.Ordinal) || name.EndsWith('市')) return name;
        return name switch
        {
            "北京" or "天津" or "上海" or "重庆" => name + "市",
            "内蒙古" => "内蒙古自治区", "广西" => "广西壮族自治区", "西藏" => "西藏自治区", "宁夏" => "宁夏回族自治区", "新疆" => "新疆维吾尔自治区",
            "香港" or "澳门" => name + "特别行政区",
            _ => name + "省"
        };
    }

    // The provinces and autonomous regions whose cities are listed when one is typed. Not the municipalities, Hong Kong and Macau:
    // each is a city of its own, found by Xiaomi with its districts. Not Taiwan: Xiaomi's search finds none of its cities.
    private static readonly string[] Provinces = ["河北", "山西", "辽宁", "吉林", "黑龙江", "江苏", "浙江", "安徽", "福建", "江西", "山东", "河南", "湖北", "湖南",
        "广东", "海南", "四川", "贵州", "云南", "陕西", "甘肃", "青海", "内蒙古", "广西", "西藏", "宁夏", "新疆"];

    // The province the words name, by its short name ("黑龙江", as China Weather's list names it) or in full ("黑龙江省",
    // "广西壮族自治区"); null for any other words.
    public static string? ProvinceOf(string typed)
    {
        typed = typed.Trim();
        return Provinces.FirstOrDefault(province => typed == province || typed == Province(province));
    }

    // ---- The services' answers ----

    // China Weather's list, as a script: var city_data = {"黑龙江": {"七台河": {"新兴": {"AREAID": "101051001", "NAMECN": "新兴"},
    // "七台河": {"AREAID": "101051002", …}}, …}, …}; the names have no endings. The cities of each province in its order, each with
    // the number of its own entry, the one of the city's name (七台河's is 101051002, not 新兴's), else of its first.
    public static Dictionary<string, List<(string Name, string Code)>> ParseRegions(string? body)
    {
        var regions = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(body)) return regions;
        int from = body.IndexOf('{'), to = body.LastIndexOf('}');
        if (from < 0 || to <= from) return regions;
        try
        {
            using var doc = JsonDocument.Parse(body[from..(to + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return regions;
            foreach (var province in doc.RootElement.EnumerateObject())
            {
                if (province.Value.ValueKind != JsonValueKind.Object) continue;
                var cities = new List<(string, string)>();
                foreach (var city in province.Value.EnumerateObject())
                {
                    if (city.Value.ValueKind != JsonValueKind.Object) continue;
                    var entry = city.Value.TryGetProperty(city.Name, out var own) ? own : city.Value.EnumerateObject().Select(county => county.Value).FirstOrDefault();
                    string code = entry.ValueKind == JsonValueKind.Object ? Json.Text(entry, "AREAID") ?? "" : "";
                    if (city.Name.Trim().Length > 0 && code.Length == 9 && code.All(char.IsAsciiDigit)) cities.Add((city.Name.Trim(), code));
                }
                if (cities.Count > 0) regions[province.Name.Trim()] = cities;
            }
        }
        catch (JsonException) { }
        return regions;
    }

    // What a search for a province shows: the province up top, then the places that answer the words otherwise ("吉林" is also
    // 吉林市); under the line the province's cities, by China Weather's names ("哈尔滨", "大兴安岭"), each looked up when added.
    public static PlaceResults ProvinceResults(string province, IReadOnlyList<(string Name, string Code)> cities, PlaceResults found)
    {
        string full = Province(province);
        var below = cities.Select(city => new Place(city.Name, [full], "中国", PlaceKind.City, null, null, city.Code)).ToList();
        return new([new Place(full, [], "中国", PlaceKind.Province, null, null), .. found.Places], below);
    }

    // Xiaomi's search and reverse lookup: [{name "余杭区", affiliation "杭州市, 浙江, 中国", latitude "30.274", longitude, locationKey
    // "weathercn:101210106" or "accu:328328"}]. Its names are in the language typed ("伦敦｜伦敦, 英国", "London｜London, United Kingdom").
    public static List<Place> ParseXiaomi(string? json)
    {
        var places = new List<Place>();
        if (string.IsNullOrWhiteSpace(json)) return places;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return places;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string name = Json.Text(item, "name")?.Trim() ?? "";
                double? latitude = Json.Number(item, "latitude"), longitude = Json.Number(item, "longitude");
                if (name.Length == 0 || latitude is null || longitude is null) continue;
                var levels = (Json.Text(item, "affiliation") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
                if (levels.Count == 0) continue;
                string country = levels[^1];
                levels.RemoveAt(levels.Count - 1);
                levels.Reverse();
                string key = Json.Text(item, "locationKey") ?? Json.Text(item, "key") ?? "";
                if (InChina(country))
                {
                    // From the largest: the province first, without the place itself (in English a city is listed under its own
                    // name: "Hangzhou｜Hangzhou, Zhejiang, China"). A place under a city, or a district or county of a
                    // municipality, is a county.
                    levels = [.. levels.Where(level => !string.Equals(level, name, StringComparison.OrdinalIgnoreCase))];
                    if (levels.Count > 0) levels[0] = Province(levels[0]);
                    string code = key.StartsWith("weathercn:", StringComparison.Ordinal) ? key["weathercn:".Length..] : "";
                    bool county = levels.Count >= 2 || name.EndsWith('区') || name.EndsWith('县') || name.EndsWith('旗');
                    places.Add(new Place(name, [.. levels], country, county ? PlaceKind.County : PlaceKind.City, latitude, longitude, code, county ? code : ""));
                }
                else places.Add(new Place(name, [.. levels.Where(level => !string.Equals(level, name, StringComparison.OrdinalIgnoreCase)).Take(1)], country, PlaceKind.Abroad, latitude, longitude));
            }
        }
        catch (JsonException) { }
        return places;
    }

    // China Weather's search, as a script: ([{"ref":"101210106015~zhejiang~五常街道~wuchangjiedao~余杭~yuhang~0571~311100~zhejiang~浙江"}]),
    // at most twenty. Only towns and streets are taken (twelve digits, the first nine the county's): its cities and counties come
    // from Xiaomi with their full names and positions, and a name that is not an administrative one (a museum, a ski run, an
    // industrial park, "东莞生态园", "山河屯林业局") is left out.
    public static List<Place> ParseWeatherCn(string? body)
    {
        var places = new List<Place>();
        if (string.IsNullOrWhiteSpace(body)) return places;
        int from = body.IndexOf('['), to = body.LastIndexOf(']');
        if (from < 0 || to <= from) return places;
        try
        {
            using var doc = JsonDocument.Parse(body[from..(to + 1)]);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var fields = (Json.Text(item, "ref") ?? "").Split('~');
                if (fields.Length < 10) continue;
                string id = fields[0], name = fields[2].Trim(), county = fields[4].Trim();
                if (id.Length != 12 || !id.All(char.IsAsciiDigit) || name.Length == 0) continue;
                PlaceKind? kind = name.EndsWith("街道", StringComparison.Ordinal) || name.EndsWith("办事处", StringComparison.Ordinal) ? PlaceKind.Street
                    : name.EndsWith('镇') || name.EndsWith('乡') || name.EndsWith("苏木", StringComparison.Ordinal) ? PlaceKind.Town
                    : name.EndsWith('村') ? PlaceKind.Village : null;
                if (kind is null) continue;
                places.Add(new Place(name, [.. new[] { Province(fields[^1]), county }.Where(level => level.Length > 0)], "中国", kind.Value, null, null, id, id[..9], county));
            }
        }
        catch (JsonException) { }
        return places;
    }

    // Open-Meteo's place names in English: {results: [{name, admin1, country, country_code, feature_code, population, latitude,
    // longitude, timezone}]}, in its own order (the larger and the seats first). The mainland's places are not taken from it (China's
    // own services name them), and a small village of the name is left out when a city or a seat of it is found.
    public static List<Place> ParseOpenMeteo(string? json, out bool mainland)
    {
        mainland = false;
        var places = new List<(Place Place, bool Small)>();
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (Json.Get(doc.RootElement, "results") is not { ValueKind: JsonValueKind.Array } results) return [];
            foreach (var item in results.EnumerateArray())
            {
                string name = Json.Text(item, "name")?.Trim() ?? "", code = Json.Text(item, "country_code") ?? "";
                double? latitude = Json.Number(item, "latitude"), longitude = Json.Number(item, "longitude");
                if (name.Length == 0 || latitude is null || longitude is null) continue;
                if (code == "CN") { mainland = true; continue; }
                string state = Json.Text(item, "admin1")?.Trim() ?? "", feature = Json.Text(item, "feature_code") ?? "";
                bool seat = feature is "PPLC" or "PPLG" || feature.StartsWith("PPLA", StringComparison.Ordinal) || feature.StartsWith("ADM", StringComparison.Ordinal);
                bool small = !seat && (Json.Number(item, "population") ?? 0) < SmallPlace;
                string[] above = state.Length == 0 || string.Equals(state, name, StringComparison.OrdinalIgnoreCase) ? [] : [state];
                places.Add((new Place(name, above, Json.Text(item, "country") ?? code, PlaceKind.Abroad, latitude, longitude, CountryCode: code, TimeZone: Json.Text(item, "timezone")), small));
            }
        }
        catch (JsonException) { return []; }
        bool large = places.Any(place => !place.Small);
        return [.. places.Where(place => !large || !place.Small).Select(place => place.Place)];
    }
    public const long SmallPlace = 10_000;

    // China Weather's place by the network address, as a script: var ip="…";var id="101281601";var addr="广东,东莞,东莞"; Only a
    // place in the mainland (a number starting 101) is taken.
    public static (string Code, string Province, string City, string County)? ParseIp(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        string? Value(string name)
        {
            int at = body.IndexOf("var " + name + "=\"", StringComparison.Ordinal);
            if (at < 0) return null;
            at += name.Length + 6;
            int end = body.IndexOf('"', at);
            return end > at ? body[at..end] : null;
        }
        var parts = (Value("addr") ?? "").Split(',', StringSplitOptions.TrimEntries);
        string code = Value("id") ?? "";
        if (code.Length != 9 || !code.StartsWith("101", StringComparison.Ordinal) || !code.All(char.IsAsciiDigit) || parts.Length < 3 || parts.Any(part => part.Length == 0)) return null;
        return (code, parts[0], parts[1], parts[2]);
    }

    // BigDataCloud's place at a position: the city, the state or province and the country, and the levels of the administration
    // by their number (China: 4 the province, 5 the city, 6 the county, 8 the street). Its Chinese mixes the two scripts
    // ("西雅圖", "餘杭區"): every name is given in simplified characters.
    public sealed record Located(string City, string Subdivision, string Country, string CountryCode, Dictionary<int, string> Levels);
    public static Located? ParseBigDataCloud(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string city = Json.Text(root, "city") is { Length: > 0 } c ? c : Json.Text(root, "locality") ?? "";
            string country = Json.Text(root, "countryName") ?? "", code = Json.Text(root, "countryCode") ?? "";
            if (code.Length == 0) return null;
            var levels = new Dictionary<int, string>();
            if (Json.Get(root, "localityInfo") is { } info && Json.Get(info, "administrative") is { ValueKind: JsonValueKind.Array } list)
                foreach (var level in list.EnumerateArray())
                    if (Json.Number(level, "adminLevel") is { } number && Json.Text(level, "name") is { Length: > 0 } name) levels.TryAdd((int)number, Simplified(name));
            return new Located(Simplified(city), Simplified(Json.Text(root, "principalSubdivision") ?? ""), Simplified(country), code, levels);
        }
        catch (JsonException) { return null; }
    }

    // A place abroad by BigDataCloud: "西雅图 · 华盛顿州 · 美国"; the state is left out where it is the city's name ("New York City",
    // "New York").
    public static string AbroadName(Located place)
    {
        string city = place.City, state = place.Subdivision;
        bool same = state.Length == 0 || city.Length == 0 || city.StartsWith(state, StringComparison.OrdinalIgnoreCase) || state.StartsWith(city, StringComparison.OrdinalIgnoreCase);
        return City.Compose(city, same ? "" : state, place.Country);
    }

    private static readonly string[] Municipalities = ["北京市", "天津市", "上海市", "重庆市"];

    // The levels of a place in the mainland, from the smallest: Xiaomi's place (by the position its names have no endings: "余杭｜
    // 杭州, 浙江, 中国"; by a search they do), each name given in full by BigDataCloud's level of the same place ("余杭区", "杭州市"),
    // and with BigDataCloud's street or town in front when the position is precise and both name the same county. Unsure: a name
    // is still without its ending, to be found by Xiaomi's search for the county.
    public static (string[] Levels, bool Unsure) MainlandNames(Place place, Located? located, bool precise)
    {
        string province = place.Above.FirstOrDefault() ?? "";
        // Under a municipality the place is a district; a city without counties (东莞) is the city.
        bool municipality = Municipalities.Contains(province);
        string? county = place.Above.Length >= 2 || municipality ? place.Name : null;
        string city = place.Above.Length >= 2 ? place.Above[1] : municipality ? province : place.Name;
        var levels = located?.Levels ?? [];
        string? Same(int level, string? name) => name is { Length: > 0 } && levels.TryGetValue(level, out var full) && full.StartsWith(name, StringComparison.Ordinal) ? full : null;
        string? fullCounty = county is null ? null : Same(6, county) ?? (HasSuffix(county) ? county : null);
        string? fullCity = Same(5, city) ?? (HasSuffix(city) ? city : null);
        string? street = precise && county is not null && Same(6, county) is not null && levels.TryGetValue(8, out var named)
            && (named.EndsWith("街道", StringComparison.Ordinal) || named.EndsWith('镇') || named.EndsWith('乡')) ? named : null;
        string?[] parts = precise ? [street, fullCounty ?? county, fullCity ?? city, province] : [fullCity ?? city, province];
        return ([.. parts.Where(part => part is { Length: > 0 }).Select(part => part!).Distinct()], county is not null && fullCounty is null || fullCity is null);
    }

    // A place in the mainland by BigDataCloud alone (Xiaomi did not answer), from the smallest: the street or town when the
    // position is precise, the county, the city, the province ("五常街道", "余杭区", "杭州市", "浙江省"); to the city otherwise.
    public static string[] MainlandNames(Located located, bool precise)
    {
        var names = new List<string>();
        if (precise && located.Levels.TryGetValue(8, out var street) && (street.EndsWith("街道", StringComparison.Ordinal) || street.EndsWith('镇') || street.EndsWith('乡'))) names.Add(street);
        foreach (int level in precise ? new[] { 6, 5, 4 } : [5, 4])
            if (located.Levels.TryGetValue(level, out var name) && name.Length > 0) names.Add(name);
        return [.. names.Distinct()];
    }

    // The city of China Weather's number ("101281601", "东莞") among Xiaomi's places: the city of the same prefecture (the number's
    // first seven digits), else the city of the name, else the place of the number, else the first place of the prefecture
    // (Xiaomi has no city for some: "果洛" finds only its counties).
    public static Place? CityOf(string code, string name, IEnumerable<Place> places)
    {
        var found = places.Where(place => place.InChina && place.Latitude is not null && place.Code.Length == 9).ToList();
        return found.FirstOrDefault(place => place.Kind == PlaceKind.City && place.Code[..7] == code[..7])
            ?? found.FirstOrDefault(place => place.Kind == PlaceKind.City && place.Name.StartsWith(name, StringComparison.Ordinal))
            ?? found.FirstOrDefault(place => place.Code == code)
            ?? found.FirstOrDefault(place => place.Code[..7] == code[..7]);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength, [Out] char[] destination, int destinationLength, IntPtr version, IntPtr reserved, IntPtr sortHandle);
    private const uint SimplifiedChinese = 0x02000000;
    // Traditional characters as simplified ones (Windows' own mapping); other text is left as it is.
    public static string Simplified(string text)
    {
        if (!Chinese(text)) return text;
        var result = new char[text.Length * 2 + 1];
        try { return LCMapStringEx("zh-CN", SimplifiedChinese, text, text.Length, result, result.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) is > 0 and var length ? new string(result, 0, length) : text; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return text; }
    }

    // ---- The order of the results ----

    // Whether a name is the words typed, alone or with an administrative ending ("东莞" → "东莞市", "余杭" → "余杭街道").
    public static bool Answers(Place place, string typed)
        => string.Equals(place.Name, typed, StringComparison.OrdinalIgnoreCase)
            || place.Name.StartsWith(typed, StringComparison.Ordinal) && Suffixes.Contains(place.Name[typed.Length..]);

    // Cities (and the places abroad) first, then counties, towns and streets, villages last, whoever names them ("深圳村" of 桃园市 in
    // Xiaomi's places abroad comes after 深圳市).
    private static int Rank(Place place) => place.Name.EndsWith('村') ? 3 : place.Kind switch { PlaceKind.County => 1, PlaceKind.Street or PlaceKind.Town => 2, PlaceKind.Village => 3, _ => 0 };

    // The results of one search. places: the places with a position (Xiaomi's or Open-Meteo's) in their source's order; towns:
    // China Weather's towns and streets, which take their county's position and levels when the county is among the places
    // ("浙江省 · 杭州市 · 余杭区"), and else keep the province and the county China Weather gives ("山东省 · 莒县") until added.
    //
    // Shown first, one to a row, the places whose names answer the words, cities, then counties, then towns and streets, then
    // villages; only when none does, the places whose names contain them. Under the line, the level below the first row when it
    // is a city or a county. Of two places at the very same position the first stays (a district abolished and merged keeps its
    // successor's coordinates: 江干区 and 钱塘区).
    public static PlaceResults Merge(string typed, IReadOnlyList<Place> places, IReadOnlyList<Place> towns)
    {
        typed = typed.Trim();
        var all = new List<Place>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positions = new HashSet<(double, double)>();
        foreach (var place in places)
        {
            if (!names.Add(place.Name + "|" + place.AboveLine + "|" + place.Country)) continue;
            if (place.Latitude is { } latitude && place.Longitude is { } longitude && !positions.Add((latitude, longitude))) continue;
            all.Add(place);
        }
        var counties = all.Where(place => place.InChina && place.Code.Length == 9).GroupBy(place => place.Code).ToDictionary(group => group.Key, group => group.First());
        foreach (var town in towns)
        {
            var placed = counties.TryGetValue(town.CountyCode, out var county)
                ? town with { Above = [.. county.Above, county.Name], Latitude = county.Latitude, Longitude = county.Longitude }
                : town;
            if (names.Add(placed.Name + "|" + placed.AboveLine + "|" + placed.Country)) all.Add(placed);
        }
        if (all.Count == 0 || typed.Length == 0) return PlaceResults.None;
        var answering = all.Where(place => Answers(place, typed)).ToList();
        if (answering.Count == 0) answering = [.. all.Where(place => place.Name.Contains(typed, StringComparison.OrdinalIgnoreCase))];
        var shown = answering.Select((place, index) => (Place: place, Index: index)).OrderBy(item => Rank(item.Place)).ThenBy(item => item.Index).Select(item => item.Place).ToList();
        if (shown.Count == 0) return PlaceResults.None;
        var first = shown[0];
        List<Place> Towns(string code) => [.. all.Where(place => place.Kind is PlaceKind.Street or PlaceKind.Town or PlaceKind.Village && place.CountyCode == code)];
        // A city's districts first, then its counties and county-level cities, each in the source's order; a city without
        // counties (东莞市) has towns of its own.
        var below = first.Kind switch
        {
            PlaceKind.City when first.InChina => all.Where(place => place.Kind == PlaceKind.County && place.Above.Contains(first.Name)).OrderBy(place => place.Name.EndsWith('区') ? 0 : 1).ToList() is { Count: > 0 } districts
                ? districts : Towns(first.Code),
            PlaceKind.County => Towns(first.Code),
            _ => []
        };
        below = [.. below.Where(place => !shown.Contains(place))];
        return new PlaceResults(shown, below);
    }

    // China Weather answers at most twenty places at a time.
    public const int WeatherCnLimit = 20;

    // How many places China Weather's answer holds, of every kind (the county itself, scenic spots and parks included).
    public static int WeatherCnCount(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return 0;
        int from = body.IndexOf('['), to = body.LastIndexOf(']');
        if (from < 0 || to <= from) return 0;
        try { using var doc = JsonDocument.Parse(body[from..(to + 1)]); return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0; }
        catch (JsonException) { return 0; }
    }

    // Whether China Weather is asked again for "<words>街道" and then "<words>镇": its answer was cut at twenty (another place's
    // towns filled it: "五常" is 黑龙江's 五常市 and its towns), no town or street of it bears the words, and the words carry no
    // ending of their own. An answer of fewer is all there is.
    public static bool WantsTowns(string typed, IEnumerable<Place> towns, int answered)
    {
        typed = typed.Trim();
        return answered >= WeatherCnLimit && Chinese(typed) && !HasSuffix(typed) && !towns.Any(town => town.Name.Contains(typed, StringComparison.Ordinal));
    }
}

// The search itself: which services are asked for some words, in what order, and what is kept. In the usual case one request
// to each service; China Weather is asked again at most twice, one after the other. An answer is kept for ten minutes, so the
// same words are not asked for again. Every request passes the request gate (WeatherHttp), which pauses a service that answers
// 403 or 429; the search then says it is unavailable and does not try again by itself.
public sealed class PlaceFinder(PlaceFinder.Fetch fetch, Func<DateTimeOffset>? clock = null)
{
    public delegate Task<HttpResult> Fetch(string source, string url, Action<HttpRequestMessage>? decorate, CancellationToken token);

    public static readonly PlaceFinder Shared = new((source, url, decorate, token) => WeatherHttp.GetAsync(source, url, token, decorate, 8));

    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, (DateTimeOffset At, object Value)> _kept = new(StringComparer.Ordinal);

    private bool TryKept<T>(string key, out T value) where T : class
    {
        lock (_kept)
        {
            if (_kept.TryGetValue(key, out var entry) && _clock() - entry.At < Keep && entry.Value is T kept) { value = kept; return true; }
            _kept.Remove(key);
        }
        value = null!;
        return false;
    }
    private void Store(string key, object value) { lock (_kept) { if (_kept.Count > 200) _kept.Clear(); _kept[key] = (_clock(), value); } }

    // Releases cached search results and the province-city list when the app trims idle memory.
    public void ReleaseMemory()
    {
        lock (_kept) { _kept.Clear(); _regions = null; }
    }

    public async Task<PlaceAnswer> SearchAsync(string words, CancellationToken token)
    {
        string typed = words.Trim();
        if (typed.Length == 0) return new(PlaceResults.None, false);
        if (TryKept<PlaceAnswer>("search|" + typed, out var kept)) return kept;
        // An answer without China Weather's towns (it refused or failed) is shown but not kept: the same words ask again.
        var (answer, whole) = PlaceSearch.Chinese(typed) ? await ChineseAsync(typed, token).ConfigureAwait(false) : (await LatinAsync(typed, token).ConfigureAwait(false), true);
        if (!answer.Unavailable && whole) Store("search|" + typed, answer);
        return answer;
    }

    // Words with Chinese characters: Xiaomi for cities, counties and the places abroad that have Chinese names, China Weather for
    // the mainland's towns and streets, and for a province China Weather's list of its cities. Xiaomi not answering makes the
    // search unavailable; China Weather not answering leaves out only the towns, or the province.
    private async Task<(PlaceAnswer Answer, bool Whole)> ChineseAsync(string typed, CancellationToken token)
    {
        var xiaomi = XiaomiAsync(typed, false, token);
        // Xiaomi paused by the gate answers at once: the search is unavailable, and China Weather is not asked for towns that would
        // not be shown.
        if (xiaomi.IsCompleted && xiaomi.Result is null) return (PlaceAnswer.Failed, false);
        string? province = PlaceSearch.ProvinceOf(typed);
        var regions = province is null ? Task.FromResult<Dictionary<string, List<(string, string)>>?>(null) : RegionsAsync(token);
        var weatherCn = TownsAsync(typed, token);
        await Task.WhenAll(xiaomi, weatherCn, regions).ConfigureAwait(false);
        if (xiaomi.Result is not { } places) return (PlaceAnswer.Failed, false);
        var (towns, answered) = weatherCn.Result;
        bool whole = towns is not null;
        towns ??= [];
        // A province's twenty answers are its counties: no town of its name is looked for.
        if (whole && province is null && PlaceSearch.WantsTowns(typed, towns, answered))
            foreach (var ending in new[] { "街道", "镇" })
            {
                var (more, _) = await TownsAsync(typed + ending, token).ConfigureAwait(false);
                if (more is null) { whole = false; break; }
                towns = [.. towns, .. more];
                if (more.Any(town => town.Name.Contains(typed, StringComparison.Ordinal))) break;
            }
        var results = PlaceSearch.Merge(typed, places, towns);
        if (province is not null)
        {
            if (regions.Result?.GetValueOrDefault(province) is { Count: > 0 } cities) results = PlaceSearch.ProvinceResults(province, cities, results);
            else whole = false;
        }
        return (new(results, false), whole);
    }

    // China Weather's list of provinces and cities, asked for once and kept until idle trim (it rarely changes); null when it
    // did not answer.
    private Dictionary<string, List<(string, string)>>? _regions;
    private async Task<Dictionary<string, List<(string, string)>>?> RegionsAsync(CancellationToken token)
    {
        lock (_kept) if (_regions is { } kept) return kept;
        var result = await fetch(PlaceSearch.WeatherCnSource, PlaceSearch.WeatherCnRegions, PlaceSearch.WeatherCnHeaders, token).ConfigureAwait(false);
        var regions = result.Status is >= 200 and < 300 ? PlaceSearch.ParseRegions(result.Body) : [];
        if (regions.Count == 0) return null;
        lock (_kept) return _regions = regions;
    }

    // Latin words: Open-Meteo's English place names. When it answers with places in the mainland (a name in pinyin, "hangzhou"),
    // they come from Xiaomi instead, put where the first of them stood; when it does not answer, Xiaomi stands in. Xiaomi's places
    // for Latin words are kept only where their names contain the words (it adds unrelated ones: "London" finds Siguel).
    private async Task<PlaceAnswer> LatinAsync(string typed, CancellationToken token)
    {
        var result = await fetch(PlaceSearch.OpenMeteoSource, PlaceSearch.OpenMeteoSearch(typed), null, token).ConfigureAwait(false);
        List<Place> places;
        if (result.Status is >= 200 and < 300)
        {
            places = PlaceSearch.ParseOpenMeteo(result.Body, out bool mainland);
            if (mainland)
            {
                var chinese = await XiaomiAsync(typed, true, token).ConfigureAwait(false);
                if (chinese is null) return PlaceAnswer.Failed;
                places = [.. Bearing(chinese).Where(place => place.InChina), .. places];
            }
        }
        else
        {
            var fallback = await XiaomiAsync(typed, true, token).ConfigureAwait(false);
            if (fallback is null) return PlaceAnswer.Failed;
            places = Bearing(fallback);
        }
        return new(PlaceSearch.Merge(typed, places, []), false);

        List<Place> Bearing(List<Place> found) => [.. found.Where(place => place.Name.Contains(typed, StringComparison.OrdinalIgnoreCase))];
    }

    private async Task<List<Place>?> XiaomiAsync(string name, bool english, CancellationToken token)
    {
        var result = await fetch(PlaceSearch.XiaomiSource, PlaceSearch.XiaomiSearch(name, english), null, token).ConfigureAwait(false);
        return result.Status is >= 200 and < 300 ? PlaceSearch.ParseXiaomi(result.Body) : null;
    }

    // China Weather's towns and streets for the words, and how many places its answer held; null when it did not answer.
    private async Task<(List<Place>? Towns, int Answered)> TownsAsync(string name, CancellationToken token)
    {
        var result = await fetch(PlaceSearch.WeatherCnSource, PlaceSearch.WeatherCnSearch(name), PlaceSearch.WeatherCnHeaders, token).ConfigureAwait(false);
        return result.Status is >= 200 and < 300 ? (PlaceSearch.ParseWeatherCn(result.Body), PlaceSearch.WeatherCnCount(result.Body)) : (null, 0);
    }

    // A place made ready to add: a city of a province's list is Xiaomi's city of its number; a town whose county was not among the
    // search's places is given the county's position and city, from Xiaomi's search for the county by its name, matched by the
    // county's number. Null when that cannot be found.
    public async Task<Place?> ResolveAsync(Place place, CancellationToken token)
    {
        if (place.Latitude is not null && place.Longitude is not null) return place;
        if (place.Kind == PlaceKind.City) return place.Code.Length == 9 ? await CityAsync(place.Code, place.Name, token).ConfigureAwait(false) : null;
        if (place.CountyCode.Length != 9 || place.CountyName.Length == 0) return null;
        var county = await CountyAsync(place.CountyCode, place.CountyName, token).ConfigureAwait(false);
        return county is null ? null : place with { Above = [.. county.Above, county.Name], Latitude = county.Latitude, Longitude = county.Longitude };
    }

    // A county or city of the mainland by its China Weather number, looked up by its name ("余杭", "莒县"; Xiaomi's own names have no
    // ending): Xiaomi's place of that number, with its full name and position. Kept like a search.
    public async Task<Place?> CountyAsync(string code, string name, CancellationToken token)
    {
        if (TryKept<Place>("county|" + code, out var kept)) return kept;
        var found = await XiaomiAsync(name, false, token).ConfigureAwait(false);
        var county = found?.FirstOrDefault(place => place.Code == code);
        if (county is not null) Store("county|" + code, county);
        return county;
    }

    // The city of China Weather's number ("101281601", "东莞": the place for the network address, a city of a province's list),
    // from Xiaomi's search for the city's name.
    public async Task<Place?> CityAsync(string code, string name, CancellationToken token)
    {
        if (TryKept<Place>("city|" + code, out var kept)) return kept;
        var found = await XiaomiAsync(name, false, token).ConfigureAwait(false);
        var city = found is null ? null : PlaceSearch.CityOf(code, name, found);
        if (city is not null) Store("city|" + code, city);
        return city;
    }
}
