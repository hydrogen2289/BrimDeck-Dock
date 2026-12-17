using BrimDeck.Core;
using static PlaceRecorded;

// City search and located place naming against recorded service payloads (PlaceRecorded, no network).
static class PlaceSearchTests
{
    private static string[] Names(IEnumerable<Place> places) => [.. places.Select(place => place.Name)];

    public static async Task Run(Action<string, bool> check)
    {
        CityNames(check);
        Results(check);
        await Requests(check);
        Located(check);
    }

    private static void CityNames(Action<string, bool> check)
    {
        City Seoul(string country) => new("首尔 · 首尔 · 韩国", 37.56, 126.97) { CountryCode = country, TimeZoneId = "Asia/Seoul" };
        check("City names & GCJ-02: Compose/Brief/GeoPartsOf preserve levels and InMainland/ToGcj02 exclude KR/HK/TW",
            City.Compose("天津", "天津市", "中国") == "天津 · 天津市 · 中国"
            && City.Compose("杭州", "", "浙江省", "中国") == "杭州 · 浙江省 · 中国"
            && new City("洪山 · 武汉 · 湖北省 · 中国", 0, 0).Brief == "洪山 · 武汉"
            && City.GeoPartsOf("洪山 · 武汉 · 湖北省 · 中国") == ("武汉", "湖北省")
            && City.GeoPartsOf("伦敦 · 安大略 · 加拿大") == ("伦敦", "安大略")
            && !Geo.InMainland(Seoul("KR")) && Geo.ToGcj02(Seoul("KR")) == (37.56, 126.97)
            && Geo.InMainland(new City("北京 · 北京市 · 中国", 39.90, 116.41) { CountryCode = "CN", TimeZoneId = "Asia/Shanghai" })
            && !Geo.InMainland(new City("香港 · 香港 · 中国", 22.30, 114.17) { TimeZoneId = "Asia/Hong_Kong", CountryCode = "CN" })
            && !Geo.InMainland(new City("台北 · 台湾 · 中国", 25.03, 121.56) { TimeZoneId = "Asia/Taipei" }));
    }

    private static void Results(Action<string, bool> check)
    {
        // Hangzhou: city up top, districts/counties below (江干区 deduplicated); Yuhang: county + street + towns below at county position.
        var hangzhou = PlaceSearch.Merge("杭州", PlaceSearch.ParseXiaomi(XiaomiHangzhou), PlaceSearch.ParseWeatherCn(WeatherCnHangzhou));
        var towns = PlaceSearch.ParseWeatherCn(WeatherCnYuhang);
        var yuhang = PlaceSearch.Merge("余杭", PlaceSearch.ParseXiaomi(XiaomiYuhang), towns);
        check("Place search: merges Hangzhou districts (dropping duplicate 江干区) and Yuhang towns/streets with county coordinates",
            hangzhou.Places is [{ Name: "杭州市", Kind: PlaceKind.City, AboveLine: "浙江省" }]
            && Names(hangzhou.Below).SequenceEqual(["临平区", "萧山区", "余杭区", "临安区", "富阳区", "上城区", "西湖区", "滨江区", "下城区", "钱塘区", "拱墅区", "桐庐县", "淳安县", "建德市"])
            && hangzhou.Places[0].ToCity() is { Name: "杭州市 · 浙江省 · 中国", LocationId: "101210101", CountryCode: "CN", Latitude: 30.319 }
            && towns.Count == 19 && towns.All(t => t.CountyCode == "101210106" && t.CountyName == "余杭")
            && Names(yuhang.Places).SequenceEqual(["余杭区", "余杭街道"]) && yuhang.Below.Count == 18
            && yuhang.Below.All(p => p.Latitude == 30.274 && p.Longitude == 119.979)
            && yuhang.Below.First(p => p.Name == "五常街道").ToCity() is { Name: "五常街道 · 余杭区 · 杭州市 · 浙江省 · 中国", LocationId: "101210106" });

        // County-less city (Dongguan), county-level city (Wuchang), Shenzhen village, and non-administrative filtering (airports/parks/forestry).
        var dongguan = PlaceSearch.Merge("东莞", PlaceSearch.ParseXiaomi(XiaomiDongguan), PlaceSearch.ParseWeatherCn(WeatherCnDongguan));
        var wuchang = PlaceSearch.Merge("五常", PlaceSearch.ParseXiaomi(XiaomiWuchang), PlaceSearch.ParseWeatherCn(WeatherCnWuchang));
        var shenzhen = PlaceSearch.Merge("深圳", PlaceSearch.ParseXiaomi(XiaomiShenzhen), PlaceSearch.ParseWeatherCn(WeatherCnShenzhen));
        check("Place search: handles county-less cities, county-level cities, Shenzhen districts/village, and excludes non-admin entries",
            Names(dongguan.Places).SequenceEqual(["东莞市", "东莞镇"]) && dongguan.Places[1] is { Kind: PlaceKind.Town, AboveLine: "山东省 · 莒县", Latitude: null }
            && dongguan.Below.Count == 15 && dongguan.Below.All(p => p.Name.EndsWith('镇') || p.Name.EndsWith("街道"))
            && Names(wuchang.Places).SequenceEqual(["五常市", "五常镇"]) && wuchang.Below.Count == 17 && !wuchang.Below.Any(p => p.Name.Contains("林业局"))
            && Names(shenzhen.Places).SequenceEqual(["深圳市", "深圳村"]) && shenzhen.Below.Count == 9
            && PlaceSearch.ParseWeatherCn("""([{"ref":"101280601029~guangdong~深圳市宝安国际机场~x~宝安~baoan~0755~518000~guangdong~广东"},{"ref":"101280601030~guangdong~深圳市大工业区~x~坪山~pingshan~0755~518000~guangdong~广东"}])""").Count == 0);

        // Abroad Chinese/English, Open-Meteo mainland exclusion, WantsTowns 20-cap cutoff, and Xiaomi Latin.
        var london = PlaceSearch.Merge("伦敦", PlaceSearch.ParseXiaomi(XiaomiLondon), []);
        var english = PlaceSearch.Merge("London", PlaceSearch.ParseOpenMeteo(OpenMeteoLondon, out bool mainland), []);
        PlaceSearch.ParseOpenMeteo(OpenMeteoHangzhou, out bool pinyin);
        check("Place search: abroad Chinese/English results, Open-Meteo mainland exclusion, and WantsTowns 20-entry cutoff",
            london.Places.Count == 4 && london.Places[0] is { Name: "伦敦", AboveLine: "", Country: "英国", Kind: PlaceKind.Abroad }
            && london.Places[0].ToCity() is { Name: "伦敦 · 英国", LocationId: "" }
            && !mainland && english.Places.Select(p => p.Above.FirstOrDefault()).SequenceEqual(["England", "Ontario", "Ohio", "Kentucky"])
            && english.Places[0].ToCity() is { Name: "London · England · United Kingdom", CountryCode: "GB", TimeZoneId: "Europe/London" }
            && pinyin && PlaceSearch.ParseOpenMeteo(OpenMeteoHangzhou, out _).Count == 0
            && new Place("Yuhang", ["Zhejiang", "Hangzhou"], "China", PlaceKind.County, 30.27, 119.98).AboveLine == "Hangzhou, Zhejiang"
            && PlaceSearch.ParseXiaomi(XiaomiHangzhouLatin)[0] is { Name: "Hangzhou", Kind: PlaceKind.City, Code: "101210101" }
            && PlaceSearch.Province("浙江") == "浙江省" && PlaceSearch.Province("广西") == "广西壮族自治区" && PlaceSearch.Chinese("五常") && !PlaceSearch.Chinese("hangzhou")
            && PlaceSearch.WeatherCnCount(WeatherCnWuchang) == 20 && PlaceSearch.WeatherCnCount(WeatherCnShenzhen) == 0
            && !PlaceSearch.WantsTowns("余杭", towns, 20) && PlaceSearch.WantsTowns("五常", PlaceSearch.ParseWeatherCn(WeatherCnDongguan), 20)
            && !PlaceSearch.WantsTowns("五常", PlaceSearch.ParseWeatherCn(WeatherCnDongguan), 19) && !PlaceSearch.WantsTowns("五常街道", [], 20));

        // Province search, region parsing, and CityOf resolution.
        var regions = PlaceSearch.ParseRegions(WeatherCnRegions);
        var heilongjiang = PlaceSearch.ProvinceResults("黑龙江", regions["黑龙江"], PlaceResults.None);
        var jilin = PlaceSearch.ProvinceResults("吉林", [("长春", "101060101"), ("吉林", "101060201")], PlaceSearch.Merge("吉林", PlaceSearch.ParseXiaomi(XiaomiHarbin.Replace("哈尔滨", "吉林")), []));
        check("Place search: province parsing, city list under province, same-name city ordering, and CityOf fallback",
            PlaceSearch.ProvinceOf(" 黑龙江省 ") == "黑龙江" && PlaceSearch.ProvinceOf("广西壮族自治区") == "广西"
            && PlaceSearch.ProvinceOf("北京") is null && PlaceSearch.ProvinceOf("香港") is null && PlaceSearch.ProvinceOf("吉林市") is null
            && regions["黑龙江"].Count == 13 && regions["黑龙江"][0] == ("哈尔滨", "101050101")
            && PlaceSearch.ParseRegions("var city_data = ;").Count == 0 && PlaceSearch.ParseRegions(null).Count == 0
            && heilongjiang.Places is [{ Name: "黑龙江省", Kind: PlaceKind.Province }] && heilongjiang.Below.Count == 13
            && Names(jilin.Places).SequenceEqual(["吉林省", "吉林市"])
            && PlaceSearch.CityOf("101050101", "哈尔滨", PlaceSearch.ParseXiaomi(XiaomiHarbin))?.Name == "哈尔滨市"
            && PlaceSearch.CityOf("101050799", "大兴安岭", PlaceSearch.ParseXiaomi(XiaomiDaxinganling))?.Name == "大兴安岭区"
            && PlaceSearch.CityOf("101060201", "吉林", PlaceSearch.ParseXiaomi(XiaomiHarbin)) is null);
    }

    private sealed class Net
    {
        public readonly List<string> Asked = [];
        public Func<string, HttpResult> Answer = _ => new("[]", 200);
        public bool Later;
        public PlaceFinder Finder() => new(async (source, url, decorate, token) =>
        {
            Asked.Add(Uri.UnescapeDataString(url));
            var answer = Answer(Uri.UnescapeDataString(url));
            if (Later && answer.Status != 0) await Task.Yield();
            return answer;
        });
    }

    private static async Task Requests(Action<string, bool> check)
    {
        static HttpResult Ok(string body) => new(body, 200);
        var net = new Net { Answer = url => url.Contains("xiaomi") ? Ok(url.Contains("余杭") ? XiaomiYuhang : "[]") : Ok(url.Contains("余杭") ? WeatherCnYuhang : "([])") };
        var finder = net.Finder();
        var yuhang = await finder.SearchAsync("余杭", CancellationToken.None);
        await finder.SearchAsync(" 余杭 ", CancellationToken.None);
        var streetNet = new Net { Answer = url => url.Contains("xiaomi") ? Ok(XiaomiWuchang) : url.EndsWith("五常街道") ? Ok(WeatherCnWuchangStreet) : Ok(WeatherCnDongguan) };
        var street = await streetNet.Finder().SearchAsync("五常", CancellationToken.None);
        var townNet = new Net { Answer = url => url.Contains("xiaomi") ? Ok(XiaomiWuchang) : url.EndsWith("cityname=五常") ? Ok(WeatherCnDongguan) : Ok("([])") };
        await townNet.Finder().SearchAsync("五常", CancellationToken.None);
        var endingNet = new Net();
        await endingNet.Finder().SearchAsync("五常街道", CancellationToken.None);
        check("Search requests: caches trimmed query, follows cut 20-entry results with 街道/镇 suffixes, and stops on explicit suffix",
            net.Asked.Count == 2 && !yuhang.Unavailable && yuhang.Results.Places.Count == 2
            && streetNet.Asked.Count == 3 && streetNet.Asked[2].EndsWith("cityname=五常街道") && street.Results.Places.Any(p => p.Name == "五常街道")
            && townNet.Asked.Count == 4 && townNet.Asked[3].EndsWith("五常镇")
            && endingNet.Asked.Count == 2);

        // Error degradation: Xiaomi 429/paused marks unavailable without caching; WeatherCN 403 returns Xiaomi only without caching.
        net = new Net { Later = true, Answer = url => url.Contains("xiaomi") ? new(null, 429) : Ok(WeatherCnYuhang) };
        finder = net.Finder();
        var refused = await finder.SearchAsync("余杭", CancellationToken.None);
        net.Answer = url => url.Contains("xiaomi") ? Ok(XiaomiYuhang) : Ok(WeatherCnYuhang);
        bool recovered429 = !(await finder.SearchAsync("余杭", CancellationToken.None)).Unavailable && net.Asked.Count == 4;
        var pausedNet = new Net { Later = true, Answer = url => url.Contains("xiaomi") ? new(null, 0) : Ok(WeatherCnYuhang) };
        var paused = await pausedNet.Finder().SearchAsync("余杭", CancellationToken.None);
        var townlessNet = new Net { Later = true, Answer = url => url.Contains("xiaomi") ? Ok(XiaomiYuhang) : new(null, 403) };
        var townlessFinder = townlessNet.Finder();
        var townless = await townlessFinder.SearchAsync("余杭", CancellationToken.None);
        townlessNet.Answer = url => url.Contains("xiaomi") ? Ok(XiaomiYuhang) : Ok(WeatherCnYuhang);
        var whole = await townlessFinder.SearchAsync("余杭", CancellationToken.None);
        check("Search errors: Xiaomi 429/pause fails fast uncached; WeatherCN 403 degrades gracefully uncached",
            refused.Unavailable && recovered429 && paused.Unavailable && pausedNet.Asked.Count == 1
            && !townless.Unavailable && Names(townless.Results.Places).SequenceEqual(["余杭区"])
            && townlessNet.Asked.Count == 4 && whole.Results.Places.Count == 2);

        // English/pinyin search, town county resolution, and province city.js caching/404 handling.
        var enNet = new Net { Answer = url => url.Contains("open-meteo") ? Ok(OpenMeteoLondon) : Ok(XiaomiLondonLatin) };
        var english = await enNet.Finder().SearchAsync("London", CancellationToken.None);
        var fbNet = new Net { Answer = url => url.Contains("open-meteo") ? new(null, 503) : Ok(XiaomiLondonLatin) };
        var fallback = await fbNet.Finder().SearchAsync("London", CancellationToken.None);
        var pyNet = new Net { Answer = url => url.Contains("open-meteo") ? Ok(OpenMeteoHangzhou) : Ok(XiaomiHangzhouLatin) };
        var pinyin = await pyNet.Finder().SearchAsync("hangzhou", CancellationToken.None);
        check("Search Latin/pinyin: Open-Meteo alone for abroad, Xiaomi fallback on 503, and Xiaomi for mainland pinyin",
            enNet.Asked.Count == 1 && english.Results.Places.Count == 4
            && fbNet.Asked.Count == 2 && fallback.Results.Places.All(p => p.Name == "London")
            && pyNet.Asked.Count == 2 && pinyin.Results.Places is [{ Name: "Hangzhou", Code: "101210101", Kind: PlaceKind.City }]);

        var townResolve = new Net { Answer = url => Ok(url.Contains("name=余杭") ? XiaomiYuhang : "[]") };
        var ready = await townResolve.Finder().ResolveAsync(PlaceSearch.ParseWeatherCn(WeatherCnWuchangStreet)[0], CancellationToken.None);
        var provNet = new Net { Answer = url => url.Contains("city.js") ? Ok(WeatherCnRegions) : url.Contains("xiaomi") ? Ok(url.Contains("name=哈尔滨") ? XiaomiHarbin : "[]") : Ok(WeatherCnWuchang) };
        var provFinder = provNet.Finder();
        var province = await provFinder.SearchAsync("黑龙江省", CancellationToken.None);
        await provFinder.SearchAsync("黑龙江", CancellationToken.None);
        var harbin = await provFinder.ResolveAsync(province.Results.Below[0], CancellationToken.None);
        var missProv = new Net { Answer = url => url.Contains("city.js") ? new(null, 404) : url.Contains("xiaomi") ? Ok("[]") : Ok("([])") };
        var missFinder = missProv.Finder();
        var listless = await missFinder.SearchAsync("黑龙江", CancellationToken.None);
        await missFinder.SearchAsync("黑龙江", CancellationToken.None);
        check("Search resolve & province: resolves town/province cities, caches city.js once, and does not cache 404",
            ready is { Latitude: 30.274, AboveLine: "浙江省 · 杭州市 · 余杭区" }
            && provNet.Asked.Count(url => url.Contains("city.js")) == 1 && province.Results.Below.Count == 13
            && harbin is { Name: "哈尔滨市", Latitude: 45.758 } && harbin.ToCity() is { Name: "哈尔滨市 · 黑龙江省 · 中国", LocationId: "101050101" }
            && listless.Results.Places.Count == 0 && !listless.Unavailable && missProv.Asked.Count == 6);
    }

    private static void Located(Action<string, bool> check)
    {
        var seattle = PlaceSearch.ParseBigDataCloud(BigDataCloudSeattle);
        var wuchang = PlaceSearch.ParseBigDataCloud(BigDataCloudWuchang)!;
        var xiaomi = PlaceSearch.ParseXiaomi(XiaomiReverseYuhang)[0];
        var other = PlaceSearch.ParseBigDataCloud(BigDataCloudWuchang.Replace("餘杭區", "西湖區"))!;
        check("Located places: BigDataCloud abroad/mainland parsing, Xiaomi+BigDataCloud agreement/fallback/mismatch, and IP parsing",
            seattle is { City: "西雅图", Subdivision: "华盛顿州", Country: "美国", CountryCode: "US" }
            && PlaceSearch.AbroadName(seattle) == "西雅图 · 华盛顿州 · 美国"
            && PlaceSearch.AbroadName(new("New York City", "New York", "United States of America", "US", [])) == "New York City · United States of America"
            && wuchang.Levels[6] == "余杭区" && wuchang.Levels[8] == "五常街道"
            && PlaceSearch.MainlandNames(xiaomi, wuchang, true) is { Unsure: false, Levels: ["五常街道", "余杭区", "杭州市", "浙江省"] }
            && PlaceSearch.MainlandNames(xiaomi, wuchang, false).Levels.SequenceEqual(["杭州市", "浙江省"])
            && PlaceSearch.MainlandNames(xiaomi, null, true) is { Unsure: true, Levels: ["余杭", "杭州", "浙江省"] }
            && PlaceSearch.MainlandNames(wuchang, true).SequenceEqual(["五常街道", "余杭区", "杭州市", "浙江省"])
            && PlaceSearch.MainlandNames(xiaomi, other, true).Levels[0] == "余杭"
            && PlaceSearch.ParseIp("""var ip="x";var id="101281601";var addr="广东,东莞,东莞";""") == ("101281601", "广东", "东莞", "东莞")
            && PlaceSearch.ParseIp("""var ip="x";var id="";var addr="";""") is null
            && PlaceSearch.CityOf("101210106", "杭州", PlaceSearch.ParseXiaomi(XiaomiHangzhou))?.Name == "杭州市");
    }
}
