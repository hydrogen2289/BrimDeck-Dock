using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace BrimDeck.Core;

// User-selectable backdrop mode for the dot-matrix weather sky card.
// Stored as int in WeatherSettings so new presets only append at the end.
public enum WeatherDotBackdropMode
{
    Auto = 0,
    Classic = 1,
    Alpine = 2,
    KarstHills = 3,
    Coastal = 4,
    LakeRiver = 5,
    Skyline = 6,
    Forest = 7,
    Desert = 8,
    Plain = 9,
    Volcanic = 10,
    TropicalIsland = 11,
    OldTown = 12,
    CanyonMesa = 13,
    Savanna = 14,
    PolarTundra = 15
}

// Runtime terrain archetype rendered along the lower horizon of the dot-matrix sky card (14 global environments + Classic).
public enum WeatherTerrainKind : byte
{
    Classic = 0,
    Alpine = 1,
    KarstHills = 2,
    Coastal = 3,
    LakeRiver = 4,
    Skyline = 5,
    Forest = 6,
    Desert = 7,
    Plain = 8,
    Volcanic = 9,
    TropicalIsland = 10,
    OldTown = 11,
    CanyonMesa = 12,
    Savanna = 13,
    PolarTundra = 14
}

// Compact immutable terrain profile passed inside WeatherSceneParams (zero per-frame heap allocation).
// RidgePacked stores 16 x 3-bit (0..7) normalized Copernicus DEM relief samples around the location when available.
public readonly record struct WeatherTerrainProfile(
    WeatherTerrainKind Kind,
    byte Seed,
    byte ReliefLevel,
    byte WaterSide,
    bool HasUrbanLights,
    bool HasWater,
    bool PermanentSnowCap,
    short ElevationMeters,
    ulong RidgePacked)
{
    public const short UnknownElevation = short.MinValue;
    public const ulong RidgeValidBit = 1UL << 63;

    public static WeatherTerrainProfile Default => new(
        WeatherTerrainKind.Classic,
        Seed: 0,
        ReliefLevel: 1,
        WaterSide: 0,
        HasUrbanLights: false,
        HasWater: false,
        PermanentSnowCap: false,
        ElevationMeters: UnknownElevation,
        RidgePacked: 0);

    public bool HasDem => ElevationMeters != UnknownElevation;

    public int SampleRidge(int sector)
    {
        if (RidgePacked == 0) return -1;
        int idx = ((sector % 16) + 16) % 16;
        return (int)((RidgePacked >> (idx * 3)) & 0x7UL);
    }

    public static WeatherTerrainProfile ForPreset(WeatherDotBackdropMode mode, byte seed = 73) => mode switch
    {
        WeatherDotBackdropMode.Classic => Default,
        WeatherDotBackdropMode.Alpine => new(WeatherTerrainKind.Alpine, seed, 3, 0, false, false, true, UnknownElevation, 0),
        WeatherDotBackdropMode.KarstHills => new(WeatherTerrainKind.KarstHills, seed, 2, 0, true, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Coastal => new(WeatherTerrainKind.Coastal, seed, 2, 2, true, true, false, UnknownElevation, 0),
        WeatherDotBackdropMode.LakeRiver => new(WeatherTerrainKind.LakeRiver, seed, 1, 0, true, true, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Skyline => new(WeatherTerrainKind.Skyline, seed, 2, 0, true, true, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Forest => new(WeatherTerrainKind.Forest, seed, 1, 0, false, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Desert => new(WeatherTerrainKind.Desert, seed, 1, 0, false, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Plain => new(WeatherTerrainKind.Plain, seed, 0, 0, false, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Volcanic => new(WeatherTerrainKind.Volcanic, seed, 3, 0, false, true, true, UnknownElevation, 0),
        WeatherDotBackdropMode.TropicalIsland => new(WeatherTerrainKind.TropicalIsland, seed, 1, 2, false, true, false, UnknownElevation, 0),
        WeatherDotBackdropMode.OldTown => new(WeatherTerrainKind.OldTown, seed, 1, 0, true, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.CanyonMesa => new(WeatherTerrainKind.CanyonMesa, seed, 2, 0, false, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.Savanna => new(WeatherTerrainKind.Savanna, seed, 0, 0, false, false, false, UnknownElevation, 0),
        WeatherDotBackdropMode.PolarTundra => new(WeatherTerrainKind.PolarTundra, seed, 1, 0, false, true, true, UnknownElevation, 0),
        _ => Default
    };

    public string Label(bool english)
    {
        string name = Kind switch
        {
            WeatherTerrainKind.Classic => english ? "Classic Hills" : "经典双丘",
            WeatherTerrainKind.Alpine => english ? "Alpine Peaks" : "高山雪峰",
            WeatherTerrainKind.KarstHills => HasWater
                ? (english ? "Karst & Lake" : "峰林湖畔")
                : (english ? "Karst Hills" : "峰林丘陵"),
            WeatherTerrainKind.Coastal => english ? "Coastal Bay" : "海滨港湾",
            WeatherTerrainKind.LakeRiver => english ? "Riverside & Lake" : "江河湖畔",
            WeatherTerrainKind.Skyline => HasWater
                ? (english ? "Waterfront Skyline" : "滨水天际线")
                : (english ? "City Skyline" : "都市天际线"),
            WeatherTerrainKind.Forest => english ? "Pine Ridge" : "林海松坡",
            WeatherTerrainKind.Desert => english ? "Desert Dunes" : "沙丘戈壁",
            WeatherTerrainKind.Plain => english ? "Open Plain" : "平原旷野",
            WeatherTerrainKind.Volcanic => english ? "Volcanic Cone" : "火山孤峰",
            WeatherTerrainKind.TropicalIsland => english ? "Tropical Bay" : "热带椰湾",
            WeatherTerrainKind.OldTown => HasWater
                ? (english ? "Waterfront Old Town" : "水城檐脊")
                : (english ? "Historic Roofs" : "古城檐脊"),
            WeatherTerrainKind.CanyonMesa => english ? "Canyon Mesa" : "丹霞台地",
            WeatherTerrainKind.Savanna => english ? "Savanna Steppe" : "疏林草原",
            WeatherTerrainKind.PolarTundra => english ? "Polar Icefield" : "极地冰原",
            _ => english ? "Classic Hills" : "经典双丘"
        };
        return HasDem ? FormattableString.Invariant($"{name} · {ElevationMeters} m") : name;
    }
}

// Cached 17-point Copernicus DEM elevation ring around a coordinate (center + 8 inner @10km + 8 outer @28km).
public sealed record WeatherTerrainDem(
    double CenterMeters,
    double MinMeters,
    double MaxMeters,
    double ReliefMeters,
    int SeaPoints,
    byte SeaSide,
    ulong RidgePacked);

// Deterministic global offline terrain inference + real Copernicus DEM fusion.
// Covers 14 worldwide geography & biome archetypes at 0 ms first-frame cost, then refines with cached 90m DEM relief & coastline azimuth.
public static class WeatherTerrainAnalyzer
{
    private static readonly string[] PolarPlaces =
    [
        "漠河", "北极", "南极", "格陵兰", "斯瓦尔巴", "特罗姆瑟", "摩尔曼斯克", "安克雷奇", "费尔班克斯", "乌斯怀亚", "努克",
        "Svalbard", "Tromso", "Tromsø", "Nuuk", "Greenland", "Fairbanks", "Anchorage", "Murmansk",
        "Yellowknife", "Ushuaia", "Antarctica", "Arctic", "Barrow", "Utqiagvik", "Mohe"
    ];

    private static readonly string[] VolcanicPlaces =
    [
        "富士", "静冈", "鹿儿岛", "樱岛", "济州", "那不勒斯", "西西里", "卡塔尼亚", "圣托里尼", "特内里费",
        "奥克兰", "基多", "阿苏", "雷克雅未克", "冰岛",
        "Fuji", "Shizuoka", "Kagoshima", "Jeju", "Naples", "Vesuvius", "Etna", "Catania", "Sicily",
        "Santorini", "Tenerife", "Auckland", "Quito", "Reykjavik", "Iceland", "Volcano"
    ];

    private static readonly string[] TropicalIslandPlaces =
    [
        "三亚", "海口", "三沙", "垦丁", "冲绳", "那霸", "普吉", "马尔代夫", "巴厘", "长滩", "迈阿密",
        "坎昆", "大溪地", "斐济", "塞班", "关岛", "毛里求斯", "塞舌尔", "檀香山", "夏威夷", "宿务", "兰卡威",
        "Sanya", "Haikou", "Okinawa", "Naha", "Phuket", "Maldives", "Bali", "Boracay", "Miami",
        "Cancun", "Tahiti", "Fiji", "Saipan", "Guam", "Mauritius", "Seychelles", "Honolulu", "Hawaii",
        "Maui", "Key West", "Caribbean", "Bahamas", "Cebu", "Langkawi", "Bora Bora", "Palau"
    ];

    private static readonly string[] OldTownPlaces =
    [
        "西安", "京都", "奈良", "平遥", "凤凰古城", "大理古城", "丽江古城", "布拉格", "佛罗伦萨", "罗马",
        "威尼斯", "爱丁堡", "布鲁日", "伊斯坦布尔", "塞维利亚", "雅典", "萨尔茨堡", "海德堡", "克拉科夫", "托莱多",
        "古城", "古镇",
        "Xi'an", "Xian", "Kyoto", "Nara", "Pingyao", "Prague", "Florence", "Rome", "Venice",
        "Edinburgh", "Bruges", "Istanbul", "Seville", "Athens", "Salzburg", "Heidelberg", "Krakow",
        "Toledo", "Old Town", "Medina"
    ];

    private static readonly string[] CanyonMesaPlaces =
    [
        "张掖", "丹霞", "延安", "榆林", "庆阳", "平凉", "天水", "兰州", "黄土", "大峡谷", "卡帕多奇亚", "佩特拉", "乌鲁鲁",
        "Zhangye", "Danxia", "Yan'an", "Yanan", "Lanzhou", "Grand Canyon", "Sedona", "Moab", "Utah",
        "Albuquerque", "Santa Fe", "El Paso", "Monument Valley", "Cappadocia", "Petra", "Uluru",
        "Alice Springs", "Arequipa", "Mesa", "Canyon", "Butte", "Badlands"
    ];

    private static readonly string[] SavannaPlaces =
    [
        "呼伦贝尔", "锡林郭勒", "鄂尔多斯", "赤峰", "通辽", "草原", "内罗毕", "约翰内斯堡", "比勒陀利亚",
        "卢萨卡", "哈拉雷", "巴西利亚", "达尔文", "温得和克", "哈博罗内",
        "Hulunbuir", "Xilin Gol", "Ordos", "Nairobi", "Johannesburg", "Pretoria", "Serengeti",
        "Lusaka", "Harare", "Brasilia", "Brasília", "Darwin", "Windhoek", "Gaborone", "Savanna", "Steppe"
    ];

    private static readonly string[] SkylineMetros =
    [
        "上海", "北京", "深圳", "广州", "香港", "台北", "东京", "大阪", "首尔", "新加坡",
        "纽约", "伦敦", "巴黎", "芝加哥", "多伦多", "迪拜", "曼谷", "吉隆坡", "天津", "法兰克福",
        "洛杉矶", "墨尔本", "圣保罗", "墨西哥城", "孟买", "雅加达", "马尼拉", "胡志明",
        "Shanghai", "Beijing", "Shenzhen", "Guangzhou", "Hong Kong", "Taipei", "Tokyo", "Osaka",
        "Seoul", "Singapore", "New York", "Manhattan", "London", "Paris", "Chicago", "Toronto",
        "Dubai", "Bangkok", "Kuala Lumpur", "Frankfurt", "Los Angeles", "Melbourne", "Sao Paulo",
        "São Paulo", "Mexico City", "Mumbai", "Jakarta", "Manila"
    ];

    private static readonly string[] CoastalPlaces =
    [
        "青岛", "厦门", "大连", "烟台", "威海", "秦皇岛", "舟山", "珠海", "汕头", "北海",
        "湛江", "日照", "连云港", "宁波", "温州", "福州", "澳门", "高雄", "花莲", "釜山",
        "悉尼", "旧金山", "圣迭戈", "尼斯", "马赛", "巴塞罗那", "里斯本", "哥本哈根", "开普敦",
        "里约", "利马", "波尔图", "都柏林", "布莱顿", "珀斯", "阿德莱德", "惠灵顿",
        "Qingdao", "Xiamen", "Dalian", "Yantai", "Weihai", "Zhuhai", "Zhoushan", "Macau",
        "Busan", "Sydney", "San Francisco", "San Diego", "Nice", "Marseille", "Barcelona", "Lisbon",
        "Copenhagen", "Cape Town", "Rio de Janeiro", "Porto", "Dublin", "Perth", "Wellington",
        "Coastal", "Coast", "Beach", "Island", "Harbor", "Harbour", "Bay"
    ];

    private static readonly string[] AlpinePlaces =
    [
        "拉萨", "林芝", "日喀则", "那曲", "昌都", "阿里", "西宁", "玉树", "香格里拉", "丽江",
        "康定", "稻城", "阿坝", "甘孜", "乌鲁木齐", "天山", "阿尔卑斯", "西藏", "青海", "高原",
        "Lhasa", "Tibet", "Qinghai", "Xining", "Lijiang", "Shangri-La", "Urumqi", "Alps",
        "Zurich", "Zürich", "Innsbruck", "Chamonix", "Zermatt", "Denver", "Aspen", "Banff",
        "Kathmandu", "La Paz", "Cusco", "Andes", "Interlaken", "Cortina", "Queenstown"
    ];

    private static readonly string[] DesertPlaces =
    [
        "敦煌", "吐鲁番", "喀什", "和田", "阿克苏", "酒泉", "嘉峪关", "哈密", "克拉玛依", "银川",
        "阿拉善", "中卫", "巴彦淖尔", "格尔木", "库尔勒", "塔里木", "沙漠", "戈壁",
        "Dunhuang", "Turpan", "Kashgar", "Hotan", "Jiuquan", "Yinchuan", "Alxa", "Golmud",
        "Sahara", "Gobi", "Abu Dhabi", "Doha", "Riyadh", "Cairo", "Phoenix", "Tucson",
        "Las Vegas", "Atacama", "Kuwait", "Muscat", "Marrakesh", "Jeddah", "Amman", "Desert"
    ];

    private static readonly string[] KarstMountainPlaces =
    [
        "贵阳", "贵州", "桂林", "阳朔", "重庆", "张家界", "黄山", "庐山", "泰安", "峨眉",
        "昆明", "大理", "腾冲", "攀枝花", "遵义", "安顺", "六盘水", "毕节", "铜仁", "黔",
        "恩施", "十堰", "太原", "曲靖", "玉溪", "郴州", "韶关", "下龙湾",
        "Guiyang", "Guizhou", "Guilin", "Yangshuo", "Chongqing", "Zhangjiajie", "Huangshan",
        "Kunming", "Dali", "Taiyuan", "Zunyi", "Anshun", "Ha Long", "Karst", "Mountain", "Ridge"
    ];

    private static readonly string[] LakeRiverPlaces =
    [
        "武汉", "杭州", "苏州", "无锡", "南京", "长沙", "南昌", "九江", "岳阳", "宜昌",
        "芜湖", "扬州", "绍兴", "嘉兴", "湖州", "洱海", "西湖", "千岛湖", "鄱阳", "洞庭",
        "太湖", "滇池", "巢湖", "日内瓦", "布达佩斯", "维也纳", "科隆", "里昂",
        "Wuhan", "Hangzhou", "Suzhou", "Wuxi", "Nanjing", "Changsha", "Nanchang", "Yangzhou",
        "Geneva", "Budapest", "Vienna", "Lyon", "Lake", "River", "Lagoon", "Canal"
    ];

    private static readonly string[] ForestPlaces =
    [
        "哈尔滨", "长春", "沈阳", "伊春", "大兴安岭", "小兴安岭", "长白山", "延边",
        "牡丹江", "神农架", "武夷山", "北海道", "札幌", "西雅图", "波特兰", "温哥华",
        "奥斯陆", "斯德哥尔摩", "赫尔辛基", "魁北克", "蒙特利尔", "慕尼黑", "黑森林",
        "Harbin", "Changchun", "Shenyang", "Yichun", "Hokkaido", "Sapporo",
        "Seattle", "Portland", "Vancouver", "Oslo", "Stockholm", "Helsinki", "Tampere",
        "Quebec", "Montreal", "Munich", "Black Forest", "Forest", "Pine", "Wood"
    ];

    private static readonly string[] WaterfrontMetros =
    [
        "上海", "深圳", "广州", "香港", "东京", "大阪", "新加坡", "纽约", "伦敦", "芝加哥", "多伦多", "迪拜", "天津", "墨尔本", "孟买", "雅加达", "威尼斯", "伊斯坦布尔",
        "Shanghai", "Shenzhen", "Guangzhou", "Hong Kong", "Tokyo", "Osaka", "Singapore",
        "New York", "Manhattan", "London", "Chicago", "Toronto", "Dubai", "Melbourne", "Mumbai", "Venice", "Istanbul"
    ];

    private static readonly string[] WaterTokens = ["湖", "江", "河", "海", "湾", "港", "岛", "滨", "浦", "滩", "洲", "泉", "溪", "潭"];
    private static readonly string[] MountainTokens = ["山", "岭", "峰", "峡", "谷", "崖", "坡", "岳", "岩"];
    private static readonly string[] ForestTokens = ["林", "森", "松", "竹", "柏"];
    private static readonly string[] UrbanTokens = ["区", "新区", "市中心", "CBD", "Downtown", "Central", "District", "Metro"];

    public static byte ComputeSeed(string? cityName, double? latitude, double? longitude)
    {
        unchecked
        {
            uint hash = 2166136261u;
            if (latitude is { } lat && longitude is { } lon && double.IsFinite(lat) && double.IsFinite(lon))
            {
                // Quantize to ~2 km grid so minor GPS jitter never changes the skyline/peak rhythm.
                int qlat = (int)Math.Round(lat * 50.0);
                int qlon = (int)Math.Round(lon * 50.0);
                hash = (hash ^ (uint)qlat) * 16777619u;
                hash = (hash ^ (uint)qlon) * 16777619u;
            }
            if (!string.IsNullOrWhiteSpace(cityName))
            {
                string first = City.FirstOf(cityName.Trim());
                foreach (char ch in first)
                    hash = (hash ^ ch) * 16777619u;
            }
            return (byte)(hash & 0xFFu);
        }
    }

    // Parse (Latitude, Longitude) directly from WeatherSnapshot.CityKey ("city/<Name>/<Lat>/<Lon>/<Id>|<source>").
    public static bool TryParseCoordsFromCityKey(string? cityKey, out double latitude, out double longitude)
    {
        latitude = 0;
        longitude = 0;
        if (string.IsNullOrWhiteSpace(cityKey)) return false;
        int pipe = cityKey.IndexOf('|');
        ReadOnlySpan<char> core = pipe >= 0 ? cityKey.AsSpan(0, pipe) : cityKey.AsSpan();
        if (!core.StartsWith("city/", StringComparison.Ordinal)) return false;
        core = core[5..];
        int s1 = core.IndexOf('/');
        if (s1 < 0) return false;
        core = core[(s1 + 1)..];
        int s2 = core.IndexOf('/');
        if (s2 < 0) return false;
        var latSpan = core[..s2];
        core = core[(s2 + 1)..];
        int s3 = core.IndexOf('/');
        var lonSpan = s3 >= 0 ? core[..s3] : core;
        if (!double.TryParse(latSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            || !double.TryParse(lonSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
            return false;
        if (!double.IsFinite(lat) || !double.IsFinite(lon) || Math.Abs(lat) > 90 || Math.Abs(lon) > 180)
            return false;
        if (lat == 0 && lon == 0) return false;
        latitude = lat;
        longitude = lon;
        return true;
    }

    public static WeatherTerrainProfile Resolve(
        WeatherDotBackdropMode mode,
        string? cityName,
        double? latitude,
        double? longitude,
        WeatherTerrainDem? dem = null,
        double? tempC = null,
        int? humidity = null)
    {
        byte seed = ComputeSeed(cityName, latitude, longitude);
        if (mode != WeatherDotBackdropMode.Auto)
        {
            var preset = WeatherTerrainProfile.ForPreset(mode, seed);
            if (dem is not null)
            {
                preset = preset with
                {
                    ElevationMeters = ClampElevation(dem.CenterMeters),
                    RidgePacked = preset.Kind is WeatherTerrainKind.Alpine or WeatherTerrainKind.KarstHills or WeatherTerrainKind.CanyonMesa ? dem.RidgePacked : 0
                };
            }
            return preset;
        }

        var offline = InferOffline(cityName, latitude, longitude, tempC, humidity);
        return dem is null ? offline : FuseWithDem(offline, cityName, latitude, longitude, dem);
    }

    public static WeatherTerrainProfile InferOffline(
        string? cityName,
        double? latitude,
        double? longitude,
        double? tempC = null,
        int? humidity = null)
    {
        byte seed = ComputeSeed(cityName, latitude, longitude);
        var levels = City.SplitLevels(cityName ?? "");
        string primary = levels.FirstOrDefault() ?? "";
        string text = TerrainNames(levels);
        bool hasCoords = latitude is { } lat && longitude is { } lon
            && double.IsFinite(lat) && double.IsFinite(lon)
            && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180
            && !(lat == 0 && lon == 0);
        double absLat = hasCoords ? Math.Abs(latitude!.Value) : 30.0;

        bool isPolar = ContainsAny(text, PolarPlaces) || (hasCoords && absLat >= 62.5);
        bool isVolcanic = ContainsAny(text, VolcanicPlaces);
        bool isTropicalIsland = ContainsAny(text, TropicalIslandPlaces);
        bool isOldTown = ContainsAny(text, OldTownPlaces);
        bool isCanyonMesa = ContainsAny(text, CanyonMesaPlaces);
        bool isSavanna = ContainsAny(text, SavannaPlaces);
        bool isMetro = ContainsAny(text, SkylineMetros);
        bool isCoastal = ContainsAny(text, CoastalPlaces);
        bool isAlpine = ContainsAny(text, AlpinePlaces);
        bool isDesert = ContainsAny(text, DesertPlaces);
        bool isKarst = ContainsAny(text, KarstMountainPlaces);
        bool isLakeRiver = ContainsAny(text, LakeRiverPlaces);
        bool isForest = ContainsAny(text, ForestPlaces);

        bool hasWaterToken = ContainsAny(primary, WaterTokens) || ContainsAny(text, WaterfrontMetros);
        bool hasMountainToken = ContainsAny(primary, MountainTokens);
        bool hasForestToken = ContainsAny(primary, ForestTokens);
        bool hasUrban = isMetro || isOldTown || ContainsAny(text, UrbanTokens);

        // Coarse continental biome priors for arbitrary coordinates without explicit toponym matches.
        bool anyNamed = isPolar || isVolcanic || isTropicalIsland || isOldTown || isCanyonMesa || isSavanna
            || isMetro || isCoastal || isAlpine || isDesert || isKarst || isLakeRiver || isForest;
        if (!anyNamed && hasCoords)
        {
            if (IsInAridBelt(latitude!.Value, longitude!.Value) && (humidity is null or <= 50)) isDesert = true;
            else if (IsInSavannaBelt(latitude!.Value, longitude!.Value)) isSavanna = true;
        }

        WeatherTerrainKind kind;
        byte relief = 1;
        bool hasWater = hasWaterToken;
        bool snowCap = false;

        if (isPolar && !isVolcanic)
        {
            kind = WeatherTerrainKind.PolarTundra;
            relief = 1;
            hasWater = true;
            snowCap = true;
        }
        else if (isVolcanic)
        {
            kind = WeatherTerrainKind.Volcanic;
            relief = 3;
            snowCap = absLat >= 32.0 || (tempC is <= 10);
            hasWater = hasWater || absLat >= 55.0 || ContainsAny(text, ["济州", "夏威夷", "西西里", "圣托里尼", "特内里费", "奥克兰", "那不勒斯", "雷克雅未克", "Jeju", "Hawaii", "Sicily", "Santorini", "Tenerife", "Auckland", "Naples", "Reykjavik"]);
        }
        else if (isTropicalIsland)
        {
            kind = WeatherTerrainKind.TropicalIsland;
            relief = 1;
            hasWater = true;
        }
        else if (isAlpine)
        {
            kind = WeatherTerrainKind.Alpine;
            relief = 3;
            snowCap = true;
        }
        else if (isCanyonMesa)
        {
            kind = WeatherTerrainKind.CanyonMesa;
            relief = 2;
            hasWater = false;
        }
        else if (isDesert && !isMetro)
        {
            kind = WeatherTerrainKind.Desert;
            relief = 1;
            hasWater = false;
        }
        else if (isOldTown)
        {
            kind = WeatherTerrainKind.OldTown;
            relief = 1;
            hasUrban = true;
            hasWater = hasWater || ContainsAny(text, ["威尼斯", "伊斯坦布尔", "布鲁日", "Venice", "Istanbul", "Bruges"]);
        }
        else if (isMetro)
        {
            kind = WeatherTerrainKind.Skyline;
            relief = 2;
            hasUrban = true;
            hasWater = hasWater || ContainsAny(text, WaterfrontMetros);
        }
        else if (isCoastal)
        {
            kind = WeatherTerrainKind.Coastal;
            relief = 2;
            hasWater = true;
        }
        else if (isKarst)
        {
            kind = WeatherTerrainKind.KarstHills;
            relief = 2;
        }
        else if (isLakeRiver)
        {
            kind = WeatherTerrainKind.LakeRiver;
            relief = 1;
            hasWater = true;
        }
        else if (isSavanna)
        {
            kind = WeatherTerrainKind.Savanna;
            relief = 0;
            hasWater = false;
        }
        else if (isForest)
        {
            kind = WeatherTerrainKind.Forest;
            relief = 1;
        }
        else if (hasMountainToken)
        {
            kind = WeatherTerrainKind.KarstHills;
            relief = 2;
        }
        else if (hasWaterToken)
        {
            kind = WeatherTerrainKind.LakeRiver;
            relief = 1;
            hasWater = true;
        }
        else if (hasForestToken || (hasCoords && absLat >= 47.0))
        {
            kind = WeatherTerrainKind.Forest;
            relief = 1;
        }
        else
        {
            kind = WeatherTerrainKind.Plain;
            relief = 0;
        }

        byte waterSide = kind is WeatherTerrainKind.Coastal or WeatherTerrainKind.TropicalIsland
            ? (hasCoords && longitude!.Value < 0 ? (byte)1 : (byte)2)
            : (byte)0;

        if (kind == WeatherTerrainKind.Alpine && tempC is <= 12) snowCap = true;

        return new WeatherTerrainProfile(
            Kind: kind,
            Seed: seed,
            ReliefLevel: relief,
            WaterSide: waterSide,
            HasUrbanLights: hasUrban,
            HasWater: hasWater,
            PermanentSnowCap: snowCap,
            ElevationMeters: WeatherTerrainProfile.UnknownElevation,
            RidgePacked: 0);
    }

    public static WeatherTerrainProfile FuseWithDem(
        WeatherTerrainProfile offline,
        string? cityName,
        double? latitude,
        double? longitude,
        WeatherTerrainDem dem)
    {
        if (!double.IsFinite(dem.CenterMeters) || dem.CenterMeters is < -500.0 or > 9000.0
            || !double.IsFinite(dem.MinMeters) || !double.IsFinite(dem.MaxMeters)
            || !double.IsFinite(dem.ReliefMeters) || dem.ReliefMeters < 0)
            return offline;
        short elev = ClampElevation(dem.CenterMeters);
        byte reliefLevel = dem.ReliefMeters switch
        {
            < 45 => 0,
            < 160 => 1,
            < 520 => 2,
            _ => 3
        };

        // The offline pass already selected the locality. Do not reclassify it using the state or country.
        bool isMetro = offline.Kind == WeatherTerrainKind.Skyline;
        bool isCuratedCultural = offline.Kind is WeatherTerrainKind.OldTown or WeatherTerrainKind.Volcanic;
        bool isDesert = offline.Kind == WeatherTerrainKind.Desert;
        bool isCanyon = offline.Kind == WeatherTerrainKind.CanyonMesa;
        bool demCoastal = dem.CenterMeters <= 55.0 && dem.SeaPoints >= 3;
        bool demAlpine = dem.CenterMeters >= 2400.0 || (dem.MaxMeters >= 2800.0 && dem.ReliefMeters >= 600.0);
        bool demMountainous = dem.ReliefMeters >= 180.0;
        double absLat = latitude is { } lat && double.IsFinite(lat) ? Math.Abs(lat) : 30.0;

        WeatherTerrainKind kind = offline.Kind;
        bool hasWater = offline.HasWater;
        byte waterSide = offline.WaterSide;
        bool snowCap = offline.PermanentSnowCap;

        if (offline.Kind == WeatherTerrainKind.PolarTundra)
        {
            kind = WeatherTerrainKind.PolarTundra;
            hasWater = dem.SeaPoints >= 1 || offline.HasWater;
            snowCap = true;
        }
        else if (demAlpine && !isCuratedCultural)
        {
            kind = WeatherTerrainKind.Alpine;
            reliefLevel = 3;
            snowCap = dem.MaxMeters >= 3100.0 || dem.CenterMeters >= 2600.0;
        }
        else if (demCoastal)
        {
            hasWater = true;
            waterSide = dem.SeaSide != 0 ? dem.SeaSide : (byte)2;
            if (isMetro)
            {
                kind = WeatherTerrainKind.Skyline;
            }
            else if (isCuratedCultural)
            {
                // Preserve Venetian/Istanbul waterfront old-town or volcanic island identity while confirming sea side.
            }
            else if (absLat <= 23.5)
            {
                kind = WeatherTerrainKind.TropicalIsland;
                reliefLevel = 1;
            }
            else if (absLat >= 60.0)
            {
                kind = WeatherTerrainKind.PolarTundra;
                snowCap = true;
            }
            else
            {
                kind = WeatherTerrainKind.Coastal;
                reliefLevel = Math.Max((byte)1, reliefLevel);
            }
        }
        else if (isDesert || isCanyon || isCuratedCultural)
        {
            // Keep curated Desert / CanyonMesa / OldTown / Volcanic identity while attaching real elevation & DEM relief.
        }
        else if (isMetro)
        {
            kind = WeatherTerrainKind.Skyline;
            if (dem.SeaPoints >= 1) hasWater = true;
        }
        else if (offline.Kind is WeatherTerrainKind.Plain or WeatherTerrainKind.Savanna)
        {
            if (demMountainous)
                kind = absLat >= 46.0 ? WeatherTerrainKind.Forest : WeatherTerrainKind.KarstHills;
            else if (dem.ReliefMeters >= 75.0 && absLat >= 44.0)
                kind = WeatherTerrainKind.Forest;
        }
        else if (offline.Kind == WeatherTerrainKind.LakeRiver && dem.ReliefMeters >= 380.0)
        {
            kind = WeatherTerrainKind.KarstHills;
            hasWater = true;
        }

        ulong ridge = kind is WeatherTerrainKind.Alpine or WeatherTerrainKind.KarstHills or WeatherTerrainKind.Coastal or WeatherTerrainKind.Forest or WeatherTerrainKind.CanyonMesa
            ? dem.RidgePacked
            : 0;

        return offline with
        {
            Kind = kind,
            ReliefLevel = reliefLevel,
            WaterSide = waterSide,
            HasWater = hasWater,
            PermanentSnowCap = snowCap,
            ElevationMeters = elev,
            RidgePacked = ridge
        };
    }

    // Build a WeatherTerrainDem summary from 17 elevation samples (index 0 = center, 1..8 = inner ring E..SE, 9..16 = outer ring E..SE).
    public static WeatherTerrainDem? SummarizeDem(ReadOnlySpan<double> samples)
    {
        if (samples.Length < 9) return null;
        double center = samples[0];
        if (!IsValidElevation(center)) return null;

        double min = center, max = center;
        int validRing = 0;
        int seaPts = 0;
        double seaCosSum = 0; // +X = East (right side of card), -X = West (left side of card)
        for (int i = 1; i < samples.Length; i++)
        {
            double v = samples[i];
            if (!IsValidElevation(v)) continue;
            validRing++;
            if (v < min) min = v;
            if (v > max) max = v;
            if (v <= 1.5)
            {
                seaPts++;
                int dirIdx = (i - 1) % 8;
                double ang = dirIdx * (Math.PI / 4.0);
                seaCosSum += Math.Cos(ang);
            }
        }
        if (validRing < 8) return null;

        double relief = max - min;
        if (!double.IsFinite(relief) || relief < 0) relief = 0;
        byte seaSide = seaPts == 0 ? (byte)0 : (seaCosSum >= -0.05 ? (byte)2 : (byte)1);

        ulong packed = WeatherTerrainProfile.RidgeValidBit;
        double span = Math.Max(40.0, relief);
        int count = Math.Min(16, samples.Length - 1);
        for (int i = 0; i < count; i++)
        {
            double v = IsValidElevation(samples[i + 1]) ? samples[i + 1] : center;
            double norm = Math.Clamp((v - min) / span, 0.0, 1.0);
            ulong q = (ulong)Math.Clamp((int)Math.Round(norm * 7.0, MidpointRounding.AwayFromZero), 0, 7);
            packed |= (q << (i * 3));
        }

        return new WeatherTerrainDem(center, min, max, relief, seaPts, seaSide, packed);
    }

    private static bool IsValidElevation(double meters) => double.IsFinite(meters) && meters is >= -500.0 and <= 9000.0;

    private static short ClampElevation(double meters)
        => !double.IsFinite(meters)
            ? WeatherTerrainProfile.UnknownElevation
            : (short)Math.Clamp((int)Math.Round(meters, MidpointRounding.AwayFromZero), -500, 9000);

    // Overseas searches return city · state · country. Only use a parent as a regional hint
    // when the preset actually describes that region (e.g. Hawaii, not the city of New York).
    private static string TerrainNames(string[] levels)
    {
        if (levels.Length == 0) return "";
        string names = levels[0];
        for (int i = 1; i < levels.Length; i++)
        {
            string level = levels[i];
            // Mainland locations can start with a street or district. Xiaomi may omit the 市 suffix.
            bool parentCity = level.EndsWith('市') || (levels[^1] == "中国" && levels.Length >= 4 && i == levels.Length - 3);
            if (parentCity || level is "北京" or "上海" or "天津" or "重庆" or "香港特别行政区" or "澳门特别行政区"
                or "西藏自治区" or "青海省" or "贵州省" or "北海道" or "夏威夷州" or "冰岛" or "格陵兰"
                or "Hawaii" or "Hokkaido" or "Sicily" or "Iceland" or "Greenland" or "Antarctica" or "Svalbard"
                or "Tibet" or "Qinghai" or "Guizhou" or "Utah" or "Maldives" or "Fiji" or "Bahamas" or "Seychelles")
                names += City.Separator + level;
        }
        return names;
    }

    private static bool ContainsAny(string text, string[] keywords)
    {
        if (text.Length == 0) return false;
        foreach (var kw in keywords)
        {
            int at = text.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            if (PlaceSearch.Chinese(kw)) return true;
            // Match whole words and phrases, so "Ridge" cannot match Cambridge or "Bay" Bayreuth.
            for (; at >= 0; at = text.IndexOf(kw, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                int end = at + kw.Length;
                if ((at == 0 || !char.IsLetterOrDigit(text[at - 1]))
                    && (end == text.Length || !char.IsLetterOrDigit(text[end])))
                    return true;
            }
        }
        return false;
    }

    private static bool IsInAridBelt(double lat, double lon)
    {
        if (lat is >= 36.5 and <= 44.5 && lon is >= 75.0 and <= 106.5) return true; // Tarim / Gobi / Hexi
        if (lat is >= 17.0 and <= 32.0 && lon is >= -13.0 and <= 58.0) return true; // Sahara & Arabia
        if (lat is >= 31.0 and <= 36.8 && lon is >= -117.5 and <= -109.5) return true; // Sonoran / Mojave
        if (lat is >= -29.0 and <= -19.0 && lon is >= 120.0 and <= 140.0) return true; // Australian Outback
        return false;
    }

    private static bool IsInSavannaBelt(double lat, double lon)
    {
        if (lat is >= -27.0 and <= 12.0 && lon is >= 14.0 and <= 42.0) return true; // East / Southern African Savanna
        if (lat is >= -20.0 and <= -6.0 && lon is >= -54.0 and <= -42.0) return true; // Brazilian Cerrado
        if (lat is >= -18.0 and <= -11.0 && lon is >= 126.0 and <= 145.0) return true; // Northern Australia Savanna
        return false;
    }
}

// Asynchronous non-blocking Copernicus DEM elevation ring service (Open-Meteo /v1/elevation, zero API key, 90-day disk cache).
public static class WeatherTerrainService
{
    private sealed class SharedFetch
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource<WeatherTerrainDem?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiters;
        private bool _closed;

        public Task<WeatherTerrainDem?> Task => _tcs.Task;
        public CancellationToken Token => _cts.Token;

        public bool TryAddWaiter()
        {
            lock (_gate)
            {
                if (_closed) return false;
                _waiters++;
                return true;
            }
        }

        public void ReleaseWaiter()
        {
            bool cancel = false;
            lock (_gate)
            {
                if (_waiters > 0) _waiters--;
                if (_waiters == 0 && !_closed)
                {
                    // Stop accepting waiters before cancellation callbacks can re-enter FetchDemAsync.
                    _closed = true;
                    cancel = true;
                }
            }
            if (cancel)
            {
                try { _cts.Cancel(); } catch { }
            }
        }

        public void Complete(WeatherTerrainDem? result)
        {
            lock (_gate) { _closed = true; }
            _tcs.TrySetResult(result);
            _cts.Dispose();
        }
    }

    public const string SourceId = "terrain";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(90);
    private static readonly ConcurrentDictionary<string, SharedFetch> InFlight = new(StringComparer.Ordinal);
    // Replace only the network call in tests, keeping the real cache and cancellation path.
    internal static Func<string, double, double, CancellationToken, Task<WeatherTerrainDem?>>? FetchOverride { get; set; }

    public static string GridKey(double latitude, double longitude)
    {
        double safeLat = double.IsFinite(latitude) ? Math.Clamp(latitude, -90.0, 90.0) : 0.0;
        double safeLon = double.IsFinite(longitude) ? Math.Clamp(longitude, -180.0, 180.0) : 0.0;
        double qlat = Math.Round(safeLat * 20.0) / 20.0;
        double qlon = Math.Round(safeLon * 20.0) / 20.0;
        if (qlat == 0) qlat = 0.0;
        if (qlon == 0) qlon = 0.0;
        return FormattableString.Invariant($"v1|{qlat:0.00},{qlon:0.00}");
    }

    public static WeatherTerrainDem? CachedDem(double latitude, double longitude, out bool fresh)
    {
        if (!ValidCoords(latitude, longitude)) { fresh = false; return null; }
        return WeatherCache.PeekMemory<WeatherTerrainDem>(SourceId, GridKey(latitude, longitude), CacheTtl, out fresh);
    }

    public static async Task<WeatherTerrainDem?> FetchDemAsync(double latitude, double longitude, CancellationToken token)
    {
        if (!ValidCoords(latitude, longitude) || token.IsCancellationRequested) return null;
        string key = GridKey(latitude, longitude);

        SharedFetch shared;
        bool owner;
        while (true)
        {
            if (InFlight.TryGetValue(key, out var existing))
            {
                if (existing.TryAddWaiter()) { shared = existing; owner = false; break; }
                InFlight.TryRemove(new KeyValuePair<string, SharedFetch>(key, existing));
                continue;
            }
            var created = new SharedFetch();
            created.TryAddWaiter();
            if (InFlight.TryAdd(key, created))
            {
                shared = created;
                owner = true;
                break;
            }
            created.Complete(null);
        }

        if (owner)
            _ = RunSharedFetchAsync(key, latitude, longitude, shared);

        try
        {
            return await shared.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            shared.ReleaseWaiter();
        }
    }

    private static async Task RunSharedFetchAsync(string key, double latitude, double longitude, SharedFetch shared)
    {
        WeatherTerrainDem? dem = null;
        try
        {
            using var cached = WeatherCache.Cached();
            dem = await WeatherCache.GetAsync<WeatherTerrainDem>(SourceId, key, CacheTtl, async ct =>
            {
                if (FetchOverride is { } custom)
                    return await custom(key, latitude, longitude, ct).ConfigureAwait(false);
                string url = BuildElevationUrl(latitude, longitude);
                var resp = await WeatherHttp.GetAsync(SourceId, url, ct, null, 8).ConfigureAwait(false);
                if (resp.Body is not { Length: > 0 }) return null;
                return ParseElevationJson(resp.Body);
            }, shared.Token, allowStale: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shared.Token.IsCancellationRequested) { }
        catch { }
        finally
        {
            InFlight.TryRemove(new KeyValuePair<string, SharedFetch>(key, shared));
            shared.Complete(dem);
        }
    }

    public static string BuildElevationUrl(double latitude, double longitude)
    {
        double safeLat = double.IsFinite(latitude) ? Math.Clamp(latitude, -90.0, 90.0) : 0.0;
        double safeLon = double.IsFinite(longitude) ? Math.Clamp(longitude, -180.0, 180.0) : 0.0;
        double qlat = Math.Round(safeLat * 20.0) / 20.0;
        double qlon = Math.Round(safeLon * 20.0) / 20.0;
        if (qlat == 0) qlat = 0.0;
        if (qlon == 0) qlon = 0.0;
        Span<double> lats = stackalloc double[17];
        Span<double> lons = stackalloc double[17];
        lats[0] = qlat;
        lons[0] = qlon;
        double cosLat = Math.Max(0.20, Math.Cos(qlat * Math.PI / 180.0));
        int idx = 1;
        ReadOnlySpan<double> radiiKm = [10.0, 28.0];
        foreach (double rKm in radiiKm)
        {
            double dLat = rKm / 111.0;
            double dLon = rKm / (111.0 * cosLat);
            for (int k = 0; k < 8; k++)
            {
                double ang = k * (Math.PI / 4.0);
                lats[idx] = Math.Clamp(Math.Round(qlat + dLat * Math.Sin(ang), 4), -89.9, 89.9);
                double rawLon = qlon + dLon * Math.Cos(ang);
                if (rawLon > 180.0) rawLon -= 360.0;
                else if (rawLon < -180.0) rawLon += 360.0;
                lons[idx] = Math.Round(rawLon, 4);
                idx++;
            }
        }

        var latParts = new string[17];
        var lonParts = new string[17];
        for (int i = 0; i < 17; i++)
        {
            latParts[i] = lats[i].ToString("0.####", CultureInfo.InvariantCulture);
            lonParts[i] = lons[i].ToString("0.####", CultureInfo.InvariantCulture);
        }
        return $"https://api.open-meteo.com/v1/elevation?latitude={string.Join(',', latParts)}&longitude={string.Join(',', lonParts)}";
    }

    public static WeatherTerrainDem? ParseElevationJson(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("elevation", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;
            int len = arr.GetArrayLength();
            if (len < 9 || len > 32) return null;
            Span<double> values = stackalloc double[len];
            for (int i = 0; i < len; i++)
            {
                var el = arr[i];
                values[i] = el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) ? d : double.NaN;
            }
            return WeatherTerrainAnalyzer.SummarizeDem(values);
        }
        catch (JsonException) { return null; }
    }

    private static bool ValidCoords(double lat, double lon)
        => double.IsFinite(lat) && double.IsFinite(lon) && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && !(lat == 0 && lon == 0);
}
