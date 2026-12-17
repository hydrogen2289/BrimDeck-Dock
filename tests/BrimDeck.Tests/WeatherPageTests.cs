using System.Globalization;
using BrimDeck.Core;

// Weather page rules: summary priority, 2-hour precipitation outlook/grades, unit/warning formatting, alerted dedup, and settings migrations.
static class WeatherPageTests
{
    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        try
        {
            Loc.Use(Loc.Chinese);
            SummaryAndRain(check);
            Text(check);
            Loc.Use(Loc.English);
            English(check);
        }
        finally { Loc.Use(language); }
        Settings(check);
        Alerted(check);
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 25, 14, 20, 0, TimeSpan.FromHours(8));

    private static WeatherSnapshot Snapshot(Func<int, HourPoint>? hour = null, int? code = 2, double? yesterdayHigh = 18, double todayHigh = 15)
    {
        var start = new DateTime(2026, 11, 25, 14, 0, 0);
        return new WeatherSnapshot
        {
            Name = "五常街道 · 余杭区 · 杭州市", Today = "2026-11-25", TimeZoneId = "", UtcOffsetMinutes = 480, FetchedAt = Now,
            Current = new CurrentPart { Temperature = 13, FeelsLike = 12, Code = code, IsDay = true },
            Hours = Enumerable.Range(0, 24).Select(i =>
            {
                var point = hour?.Invoke(i) ?? new HourPoint { Code = 2, Temperature = 13 - Math.Min(i, 12) * .5, RainProb = 0 };
                point.Time = start.AddHours(i).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
                return point;
            }).ToArray(),
            Days =
            [
                new DayPoint { Date = "2026-11-24", HighC = yesterdayHigh, LowC = 9 },
                new DayPoint { Date = "2026-11-25", HighC = todayHigh, LowC = 7, Code = 2 },
                new DayPoint { Date = "2026-11-26", HighC = 12, LowC = 8, Code = 61 }
            ]
        };
    }

    private static MinutePoint[] Minutes(Func<int, double> precip, int span = 5)
        => Enumerable.Range(0, 120 / span).Select(i => new MinutePoint
        {
            Time = Now.AddMinutes(-Now.Minute % span + i * span).ToString("yyyy-MM-ddTHH:mmzzz", CultureInfo.InvariantCulture),
            Precip = precip(i), SpanMinutes = span
        }).ToArray();

    private static void SummaryAndRain(Action<string, bool> check)
    {
        var forecast = Snapshot();
        forecast.Summary = "A forecast from the weather service";
        bool includesSummary = WeatherSummary.Sentence(forecast, Now, TemperatureUnit.Celsius).Contains(forecast.Summary, StringComparison.Ordinal);
        forecast.Minutes = Minutes(i => i >= 5 && i < 17 ? .2 : 0);
        bool showerOverrides = !WeatherSummary.Sentence(forecast, Now, TemperatureUnit.Celsius).Contains(forecast.Summary, StringComparison.Ordinal);
        var outlook = WeatherSummary.Outlook(forecast, Now);
        forecast.MinuteSummary = "未来两小时有小雨";
        bool usesMinuteSummary = WeatherSummary.Sentence(forecast, Now, TemperatureUnit.Celsius).StartsWith("未来两小时有小雨。", StringComparison.Ordinal);
        check("Weather summary & 5-min outlook: service summary, imminent shower override, 24 bars, and QWeather minute text",
            includesSummary && showerOverrides && outlook is { Bars.Length: 24, StartsIn: > 0, StopsIn: > 0, Raining: false } && usesMinuteSummary);

        var quarters = Snapshot(); quarters.Minutes = Minutes(i => i >= 2 ? .5 : 0, 15);
        var fifteen = WeatherSummary.Outlook(quarters, Now);
        var dry = Snapshot(); dry.Minutes = Minutes(_ => 0, 15);
        var ongoing = Snapshot(); ongoing.Minutes = Minutes(i => i < 3 ? 1 : 0);
        // Regression d0beade0: 7.5 mm in 5-min China grades stays grade 4; 7.6 mm enters grade 5.
        var china = RainLevels.For(true, 5);
        var abroad = RainLevels.For(false, 15);
        check("Rain outlook & grades: 15-min bars, China 5-min (7.5mm boundary) vs abroad 15-min grades, dry/missing/ongoing",
            fifteen is { Bars.Length: 8, StartsIn: 30, BarMinutes: 15 } && Math.Abs(fifteen.Bars[2] - .5) < 1e-9 && fifteen.Bars[0] == 0
            && new[] { .1, .25, .5, 1, 2.5, 7.5, 7.6 }.Select(amount => RainLevels.Of(china, amount)).SequenceEqual([0, 1, 2, 3, 4, 4, 5])
            && new[] { .1, .625, .63, 1.9, 1.91 }.Select(amount => RainLevels.Of(abroad, amount)).SequenceEqual([0, 0, 1, 1, 2])
            && WeatherSummary.Outlook(dry, Now) is { Any: false } && WeatherSummary.Outlook(Snapshot(), Now) is null
            && WeatherSummary.Outlook(ongoing, Now) is { Raining: true, StopsIn: 15 });
    }

    private static void Text(Action<string, bool> check)
    {
        check("Weather units: rounding avoids -0, Fahrenheit conversion, ranges, and imperial pressure/distance",
            WeatherText.Degree(-0.4, TemperatureUnit.Celsius) == "0°C" && WeatherText.Degree(-17.5, TemperatureUnit.Celsius) == "-18°C"
            && WeatherText.Degree(13, TemperatureUnit.Fahrenheit) == "55°F" && WeatherText.Figure(13, TemperatureUnit.Fahrenheit) == "55"
            && WeatherText.Range(7, 15, TemperatureUnit.Celsius) == "7～15°C" && WeatherText.Range(-12.4, -3, TemperatureUnit.Celsius) == "-12～-3°C"
            && WeatherText.Range(null, 15, TemperatureUnit.Celsius) == "15°C" && WeatherText.Range(null, null, TemperatureUnit.Celsius) is null
            && WeatherText.Pressure(1019, TemperatureUnit.Fahrenheit) == "30.09 inHg" && WeatherText.Pressure(1021, TemperatureUnit.Celsius) == "1021 hPa"
            && WeatherText.Distance(16.1, TemperatureUnit.Fahrenheit) == "10 mi");

        var yellow = new WarningItem { Type = "大风", Level = "yellow", Title = "杭州市气象台发布大风黄色预警" };
        var past = new WarningItem { Type = "暴雪", Level = "red", ExpireTime = Now.AddHours(-1) };
        check("Warnings & codes: severity tones, active filtering/sorting, paragraph joining, NWS name preservation, and HeFeng/freezing-rain codes",
            WeatherText.WarningName(yellow) == "大风黄色预警" && WeatherText.Tone(yellow) == WarningTone.Yellow
            && WeatherText.Tone(new WarningItem { Level = "severe" }) == WarningTone.Orange && WeatherText.Tone(new WarningItem { Level = "red" }) == WarningTone.Red
            && WeatherText.Active([yellow, past, new WarningItem { Type = "寒潮", Level = "orange" }], Now).Select(w => w.Type).SequenceEqual(["寒潮", "大风"])
            && WeatherText.Paragraphs("* WHAT...Coastal flooding\nexpected.\n\n* WHERE...Seattle.\r\n").SequenceEqual(["* WHAT...Coastal flooding expected.", "* WHERE...Seattle."])
            && WeatherText.WarningName(new WarningItem { Id = "urn:oid:2.49.0.1.840.0.abc.001.1", Type = "Small Craft Hazard", Level = "minor" }) == "Small Craft Hazard"
            && WeatherCodes.FromHeFeng("502") == 5 && WeatherCodes.FromHeFeng("507") == 9 && WeatherCodes.FromHeFeng("503") == 7 && WeatherText.Condition(5) == "霾"
            && WeatherCodes.FromText("冻雨") == 66 && WeatherCodes.FromText("小雨") == 61);

        // Exhaustive provider code mapping (QWeather 60+, CMA/Xiaomi 35+, FromText, expanded WMO Condition, MoonPhase epoch, JsonIgnore proxies, snow minutes).
        string[] qweatherKnown =
        [
            "100", "101", "102", "103", "104", "150", "151", "152", "153",
            "300", "301", "302", "303", "304", "305", "306", "307", "308", "309", "310", "311", "312", "313", "314", "315", "316", "317", "318", "350", "351", "399",
            "400", "401", "402", "403", "404", "405", "406", "407", "408", "409", "410", "456", "457", "499",
            "500", "501", "502", "503", "504", "507", "508", "509", "510", "511", "512", "513", "514", "515",
            "900", "901"
        ];
        bool allQwMapped = qweatherKnown.All(c => WeatherCodes.FromHeFeng(c).HasValue);
        bool qwSpecific = WeatherCodes.FromHeFeng("150") == 0 && WeatherCodes.HeFengIsDay("150") == false
            && WeatherCodes.FromHeFeng("102") == 1 && WeatherCodes.FromHeFeng("152") == 1
            && WeatherCodes.FromHeFeng("303") == 97 && WeatherCodes.FromHeFeng("304") == 96
            && WeatherCodes.FromHeFeng("309") == 51 && WeatherCodes.FromHeFeng("350") == 80 && WeatherCodes.FromHeFeng("351") == 82
            && WeatherCodes.FromHeFeng("403") == 38 && WeatherCodes.FromHeFeng("456") == 68 && WeatherCodes.FromHeFeng("457") == 85
            && WeatherCodes.FromHeFeng("500") == 10 && WeatherCodes.FromHeFeng("501") == 45 && WeatherCodes.FromHeFeng("509") == 47
            && WeatherCodes.FromHeFeng("504") == 6 && WeatherCodes.FromHeFeng("503") == 7 && WeatherCodes.FromHeFeng("507") == 9 && WeatherCodes.FromHeFeng("508") == 34
            && WeatherCodes.FromHeFeng("999") is null && WeatherCodes.FromHeFeng("unknown") is null;
        string[] cmaKnown =
        [
            "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13", "14", "15", "16", "17", "18", "19", "20",
            "21", "22", "23", "24", "25", "26", "27", "28", "29", "30", "31", "32", "49", "53", "54", "55", "56", "57", "58", "301", "302"
        ];
        bool cmaMapped = cmaKnown.All(c => XiaomiSource.CodeOf(c).HasValue)
            && XiaomiSource.CodeOf("17") == 38 && XiaomiSource.CodeOf("28") == 38 && XiaomiSource.CodeOf("20") == 9
            && XiaomiSource.CodeOf("29") == 6 && XiaomiSource.CodeOf("30") == 7 && XiaomiSource.CodeOf("31") == 34
            && XiaomiSource.CodeOf("32") == 47 && XiaomiSource.CodeOf("58") == 47 && XiaomiSource.CodeOf("301") == 61 && XiaomiSource.CodeOf("302") == 71
            && XiaomiSource.CodeOf("99") is null;
        bool fromTextOk = WeatherCodes.FromText("大雨") == 65 && WeatherCodes.FromText("强阵雨") == 82 && WeatherCodes.FromText("毛毛雨") == 51
            && WeatherCodes.FromText("强雷阵雨") == 97 && WeatherCodes.FromText("雷阵雨伴有冰雹") == 96 && WeatherCodes.FromText("冻雾") == 48
            && WeatherCodes.FromText("强浓雾") == 47 && WeatherCodes.FromText("薄雾") == 10 && WeatherCodes.FromText("暴雪") == 38
            && WeatherCodes.FromText("强沙尘暴") == 34 && WeatherCodes.FromText("沙尘暴") == 9 && WeatherCodes.FromText("扬沙") == 7
            && WeatherCodes.FromText("浮尘") == 6 && WeatherCodes.FromText("少云") == 1 && WeatherCodes.FromText("无") is null && WeatherCodes.FromText("") is null;
        int[] expandedWmo = [0, 1, 2, 3, 5, 6, 7, 9, 10, 18, 34, 38, 45, 47, 48, 51, 53, 55, 56, 57, 61, 63, 65, 66, 67, 68, 69, 71, 73, 75, 77, 80, 81, 82, 85, 86, 95, 96, 97, 99];
        bool allConditionsOk = expandedWmo.All(c => WeatherText.Condition(c) is { Length: > 0 } lbl && lbl != "未知")
            && WeatherText.Condition((int?)null) == "未知" && WeatherText.Condition(999) == "未知"
            && WeatherText.Precipitation(38) && WeatherText.Snow(38) && WeatherText.Sleet(68)
            && !WeatherText.Precipitation(105) && WeatherText.MoonPhase(new DateOnly(2026, 9, 26)) == "满月";
        var snapJson = System.Text.Json.JsonSerializer.Serialize(Snapshot(), new System.Text.Json.JsonSerializerOptions { IncludeFields = true });
        bool jsonClean = !snapJson.Contains("\"WeatherCode\":", StringComparison.Ordinal) && !snapJson.Contains("\"HasData\":", StringComparison.Ordinal);
        var snowMinSnap = Snapshot();
        snowMinSnap.Minutes = [new MinutePoint { Time = Now.ToString("yyyy-MM-ddTHH:mmzzz", CultureInfo.InvariantCulture), Precip = 0.4, SpanMinutes = 5, PrecipType = "snow" }];
        var snowOutlook = WeatherSummary.Outlook(snowMinSnap, Now);
        check("P1: exhaustive QWeather/CMA/FromText mappings, expanded WMO conditions, MoonPhase epoch, snow minutes, and JsonIgnore proxies",
            allQwMapped && qwSpecific && cmaMapped && fromTextOk && allConditionsOk && jsonClean && snowOutlook is { Raining: true, Snow: true });

        // P4: unified warning naming, 7 hazard icon families, lifecycle status, supersedes/dedup/offline expiry, and glyph refs.
        var blackWarn = new WarningItem { Id = "gd-1", Type = "暴雨", Level = "black" };
        var whiteWarn = new WarningItem { Id = "gd-2", Type = "台风", Level = "white" };
        var noLevelWarn = new WarningItem { Id = "no-lvl", Type = "大风", Level = "" };
        var oldSup = new WarningItem { Id = "hf-1", Type = "暴雨", Level = "yellow", IssuedAt = Now.AddHours(-2), ExpireTime = Now.AddHours(4) };
        var newSup = new WarningItem { Id = "hf-2", Type = "暴雨", Level = "orange", SupersedesIds = ["hf-1"], IssuedAt = Now.AddMinutes(-10), ExpireTime = Now.AddHours(6) };
        var upcoming = new WarningItem { Id = "hf-up", Type = "大风", Level = "orange", EffectiveAt = Now.AddMinutes(40), ExpireTime = Now.AddHours(5) };
        var expiring = new WarningItem { Id = "hf-exp", Type = "雷电", Level = "yellow", ExpireTime = Now.AddMinutes(15) };
        var offlineXiaomi = new WarningItem { Id = "weathercn:101-1-寒潮blue", Type = "寒潮", Level = "blue" };
        var activeDedup = WeatherText.Active([oldSup, newSup, upcoming, expiring, new WarningItem { Id = "hf-2-dup", Type = "暴雨", Level = "orange", IssuedAt = Now.AddMinutes(-30), ExpireTime = Now.AddHours(6) }], Now, Now);
        var offlineExpired = WeatherText.Active([offlineXiaomi], Now, Now.AddHours(-13));
        // Distinct effective time windows from the same sender/type/level must both be preserved (active ahead of upcoming).
        var winNow = new WarningItem { Id = "nws-now", Type = "Flood Watch", Level = "yellow", Sender = "NWS Seattle", IssuedAt = Now.AddHours(-2), EffectiveAt = Now.AddHours(-1), ExpireTime = Now.AddHours(2) };
        var winLater = new WarningItem { Id = "nws-later", Type = "Flood Watch", Level = "yellow", Sender = "NWS Seattle", IssuedAt = Now.AddMinutes(-5), EffectiveAt = Now.AddHours(3), ExpireTime = Now.AddHours(8) };
        var distinctWindows = WeatherText.Active([winLater, winNow], Now, Now);
        string warningGlyphRef = BrimDeck.Core.Notices.NoticeGlyphs.GlyphRef(BrimDeck.Core.Notices.NoticeGlyph.Warning);
        string cloudGlyphRef = BrimDeck.Core.Notices.NoticeGlyphs.GlyphRef(BrimDeck.Core.Notices.NoticeGlyph.Cloud);
        check("P4: warning naming, 7 hazard icons, lifecycle status, supersedes/dedup/distinct windows/offline expiry, and glyph refs",
            WeatherText.WarningName(blackWarn) == "暴雨黑色预警" && WeatherText.WarningName(whiteWarn) == "台风白色预警"
            && WeatherText.WarningName(noLevelWarn) == "大风预警"
            && WeatherText.WarningIcon(blackWarn) == WarningIconFamily.Rain
            && WeatherText.WarningIcon(whiteWarn) == WarningIconFamily.Wind
            && WeatherText.WarningIcon(expiring) == WarningIconFamily.Thunder
            && WeatherText.WarningIcon(offlineXiaomi) == WarningIconFamily.Cold
            && WeatherText.WarningIcon(new WarningItem { Type = "高温" }) == WarningIconFamily.Heat
            && WeatherText.WarningIcon(new WarningItem { Type = "大雾" }) == WarningIconFamily.FogDust
            && WeatherText.WarningIcon(new WarningItem { Type = "地质" }) == WarningIconFamily.Rain
            && WeatherText.WarningIcon(new WarningItem { Type = "其他" }) == WarningIconFamily.Generic
            && WeatherText.WarningStatusText(upcoming, Now).Contains("后生效", StringComparison.Ordinal)
            && WeatherText.WarningStatusText(expiring, Now).Contains("后解除", StringComparison.Ordinal)
            && activeDedup.Select(w => w.Id).SequenceEqual(["hf-2", "hf-up", "hf-exp"])
            && distinctWindows.Select(w => w.Id).SequenceEqual(["nws-now", "nws-later"])
            && offlineExpired.Length == 0
            && BrimDeck.Core.Notices.NoticeGlyphs.IsGlyphRef(warningGlyphRef)
            && BrimDeck.Core.Notices.NoticeGlyphs.Kind(warningGlyphRef[BrimDeck.Core.Notices.NoticeGlyphs.GlyphRefPrefix.Length..]) == BrimDeck.Core.Notices.NoticeGlyph.Warning
            && BrimDeck.Core.Notices.NoticeGlyphs.IsGlyphRef(cloudGlyphRef)
            && BrimDeck.Core.Notices.NoticeGlyphs.Kind(cloudGlyphRef[BrimDeck.Core.Notices.NoticeGlyphs.GlyphRefPrefix.Length..]) == BrimDeck.Core.Notices.NoticeGlyph.Cloud);

        // Raw QWeather /weatheralert/v1/current JSON parsing: messageType.supersedes is a JSON array and cancel messages are skipped.
        string rawQWeatherJson = """
            {
              "metadata": { "tag": "test" },
              "alerts": [
                {
                  "id": "202611250001",
                  "senderName": "杭州市气象台",
                  "issuedTime": "2026-11-25T10:00:00+08:00",
                  "effectiveTime": "2026-11-25T10:00:00+08:00",
                  "expireTime": "2026-11-25T20:00:00+08:00",
                  "messageType": { "code": "alert" },
                  "eventType": { "name": "暴雨" },
                  "color": { "code": "yellow" },
                  "headline": "杭州市气象台发布暴雨黄色预警",
                  "description": "预计6小时内降雨量将达50毫米以上。"
                },
                {
                  "id": "202611250002",
                  "senderName": "杭州市气象台",
                  "issuedTime": "2026-11-25T14:00:00+08:00",
                  "effectiveTime": "2026-11-25T14:00:00+08:00",
                  "expireTime": "2026-11-25T22:00:00+08:00",
                  "messageType": { "code": "update", "supersedes": ["202611250001", "202611250000"] },
                  "eventType": { "name": "暴雨" },
                  "color": { "code": "orange" },
                  "headline": "杭州市气象台升级发布暴雨橙色预警",
                  "description": "降雨持续增强。",
                  "instruction": "请减少外出。"
                },
                {
                  "id": "202611250003",
                  "senderName": "杭州市气象台",
                  "issuedTime": "2026-11-25T14:10:00+08:00",
                  "expireTime": "2026-11-25T15:10:00+08:00",
                  "messageType": { "code": "cancel", "supersedes": ["202611250099"] },
                  "eventType": { "name": "大风" },
                  "color": { "code": "blue" },
                  "headline": "解除大风蓝色预警"
                }
              ]
            }
            """;
        var parsedQw = HeFengSource.ParseWarningV7(rawQWeatherJson);
        var activeQw = parsedQw is not null ? WeatherText.Active(parsedQw, Now, Now) : [];
        check("QWeather raw JSON parsing: reads messageType.supersedes array, drops cancel alerts, and filters superseded active warnings",
            parsedQw is { Count: 2 }
            && parsedQw[1].SupersedesIds is { Length: 2 } && parsedQw[1].SupersedesIds.SequenceEqual(["202611250001", "202611250000"])
            && activeQw.Length == 1 && activeQw[0].Id == "202611250002" && activeQw[0].Level == "orange");
    }

    private static void Alerted(Action<string, bool> check)
    {
        static WarningItem Nws(string id, DateTimeOffset? expires = null) => new() { Id = "urn:oid:2.49.0.1.840.0." + id, Type = "Wind Advisory", Sender = "NWS Seattle WA", Level = "minor", ExpireTime = expires };
        string first = WeatherAlerted.Key("id:1", Nws("a.001")), update = WeatherAlerted.Key("id:1", Nws("b.002"));
        var record = new Dictionary<string, DateTimeOffset>();
        var clock = Now;
        check("Alerted warnings: deduplicates NWS updates by event/sender, keys other sources, and tracks New/Known/Extended/re-New",
            first == update && first == "id:1|nws|Wind Advisory|NWS Seattle WA"
            && first != WeatherAlerted.Key("id:1", new WarningItem { Id = "urn:oid:2.49.0.1.840.0.c", Type = "Wind Advisory", Sender = "NWS Portland OR" })
            && WeatherAlerted.Key("id:1", new WarningItem { Id = "10101-2026", Type = "大风" }) == "id:1|10101-2026"
            && WeatherAlerted.Key("id:1", new WarningItem { Type = "大风", Level = "yellow", IssuedAt = Now }) == "id:1|大风|yellow|" + Now.ToString("O", CultureInfo.InvariantCulture)
            && WeatherAlerted.See(record, first, clock.AddHours(6), clock) == WarningSeen.New
            && WeatherAlerted.See(record, first, clock.AddHours(6), clock.AddHours(2)) == WarningSeen.Known
            && WeatherAlerted.See(record, first, clock.AddHours(9), clock.AddHours(3)) == WarningSeen.Extended && record[first] == clock.AddHours(9)
            && WeatherAlerted.See(record, first, clock.AddDays(3).AddHours(6), clock.AddDays(3)) == WarningSeen.New);

        // Xiaomi gives no expiry and puts the issue time in the number: a cold wave issued two days ago and reissued later is
        // alerted once at the first look, however often it is fetched (every 15 minutes here) and after a deleted notice.
        static WarningItem Xiaomi(string issued, string level = "blue") => new()
        {
            Id = "weathercn:101070101-" + issued + "-寒潮" + level, Type = "寒潮", Level = level, IssuedAt = Now.AddDays(-2)
        };
        var cold = new Dictionary<string, DateTimeOffset>();
        var seen = new List<WarningSeen>();
        string key = WeatherAlerted.Key("id:1", Xiaomi("1796213820000"));
        for (int look = 0; look < 4 * 30; look++)
        {
            var at = Now.AddMinutes(15 * look);
            var warning = Xiaomi(look < 60 ? "1796213820000" : "1796299999000");
            string identity = WeatherAlerted.Key("id:1", warning);
            seen.Add(WeatherAlerted.See(cold, identity, WeatherAlerted.Until(warning, cold.TryGetValue(identity, out var known) ? known : null, at), at));
            foreach (var gone in cold.Where(pair => pair.Value < at).Select(pair => pair.Key).ToList()) cold.Remove(gone);
        }
        var listedUntil = Now.AddMinutes(15 * (4 * 30 - 1));
        check("Alerted warnings: a Xiaomi warning without an expiry is alerted once while listed and a day after, a reissue is the same warning, a new level is new",
            WeatherAlerted.FromXiaomi(Xiaomi("1")) && key == "id:1|xiaomi|寒潮|blue"
            && key == WeatherAlerted.Key("id:1", Xiaomi("1796299999000"))
            && key != WeatherAlerted.Key("id:1", Xiaomi("1796299999000", "yellow"))
            && seen[0] == WarningSeen.New && seen.Skip(1).All(s => s != WarningSeen.New) && seen.Contains(WarningSeen.Extended)
            && seen.Count(s => s == WarningSeen.Extended) <= 3
            && cold[key] >= listedUntil.AddDays(1) && cold[key] <= listedUntil.AddHours(36)
            && WeatherAlerted.See(cold, key, WeatherAlerted.Until(Xiaomi("1"), cold[key], listedUntil.AddHours(20)), listedUntil.AddHours(20)) != WarningSeen.New
            && WeatherAlerted.See(cold, key, WeatherAlerted.Until(Xiaomi("1"), cold[key], listedUntil.AddDays(3)), listedUntil.AddDays(3)) == WarningSeen.New
            && WeatherAlerted.Until(new WarningItem { ExpireTime = Now.AddHours(3) }, Now.AddDays(5), Now) == Now.AddHours(3));

        // P4b: HeFeng supersedes array transfer (same tone -> Known/Extended, upgraded tone -> New) and NWS severity escalation.
        var lifRec = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var lifTones = new Dictionary<string, WarningTone>(StringComparer.Ordinal);
        var hf1 = new WarningItem { Id = "hf-100", Type = "暴雨", Level = "yellow", ExpireTime = Now.AddHours(4) };
        var hf3Up = new WarningItem { Id = "hf-102", Type = "暴雨", Level = "orange", SupersedesIds = ["hf-101"], ExpireTime = Now.AddHours(8) };
        var nwsMod = new WarningItem { Id = "urn:oid:2.49.0.1.840.0.100", Type = "Wind Advisory", Sender = "NWS Seattle WA", Level = "moderate", ExpireTime = Now.AddHours(4) };
        var nwsSev = new WarningItem { Id = "urn:oid:2.49.0.1.840.0.101", Type = "Wind Advisory", Sender = "NWS Seattle WA", Level = "severe", ExpireTime = Now.AddHours(6) };
        var s1 = WeatherAlerted.See(lifRec, lifTones, "id:1", hf1, Now, out bool m1);
        var hf2SameExp = new WarningItem { Id = "hf-100b", Type = "暴雨", Level = "yellow", SupersedesIds = ["hf-100"], ExpireTime = Now.AddHours(4) };
        var s2SameExp = WeatherAlerted.See(lifRec, lifTones, "id:1", hf2SameExp, Now.AddMinutes(10), out bool m2SameExp);
        var hf2SameExt = new WarningItem { Id = "hf-101", Type = "暴雨", Level = "yellow", SupersedesIds = ["hf-100b", "hf-missing"], ExpireTime = Now.AddHours(6) };
        var s2 = WeatherAlerted.See(lifRec, lifTones, "id:1", hf2SameExt, Now.AddMinutes(30), out bool m2);
        var s3 = WeatherAlerted.See(lifRec, lifTones, "id:1", hf3Up, Now.AddHours(1), out bool m3);
        var n1 = WeatherAlerted.See(lifRec, lifTones, "id:2", nwsMod, Now, out _);
        var n2 = WeatherAlerted.See(lifRec, lifTones, "id:2", nwsSev, Now.AddMinutes(30), out _);
        // Backfilling missing WarningTones on an existing known record must still signal mutated=true so persistence saves it.
        var backfillRec = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) { [WeatherAlerted.Key("id:3", nwsMod)] = Now.AddHours(4) };
        var backfillTones = new Dictionary<string, WarningTone>(StringComparer.Ordinal);
        var bfSeen = WeatherAlerted.See(backfillRec, backfillTones, "id:3", nwsMod, Now, out bool bfMutated);
        var bfSeen2 = WeatherAlerted.See(backfillRec, backfillTones, "id:3", nwsMod, Now, out bool bfMutated2);
        // NoticeHub tone-only escalation re-presents even when Title/Body stay identical, while same-tone retry stays Duplicate.
        var hub = new BrimDeck.Core.Notices.NoticeHub();
        string nwsKey = "weather:test-nws-escalation";
        var modInput = new BrimDeck.Core.Notices.NoticeInput
        {
            Origin = BrimDeck.Core.Notices.NoticeOrigin.Internal, AppKey = BrimDeck.Core.Notices.NoticeKeys.Internal("weather"),
            AppName = "Weather", InstanceKey = nwsKey, EventId = $"{nwsKey}:{(int)WarningTone.Yellow}",
            Title = "Wind Advisory", Body = "Strong winds expected.", Category = BrimDeck.Core.Notices.NoticeCategory.Warning,
            Level = BrimDeck.Core.Notices.NoticeLevel.Glow, CreatedAt = Now, Glow = WeatherText.AirColors[1], Ink = "caution"
        };
        var sevInput = new BrimDeck.Core.Notices.NoticeInput
        {
            Origin = BrimDeck.Core.Notices.NoticeOrigin.Internal, AppKey = BrimDeck.Core.Notices.NoticeKeys.Internal("weather"),
            AppName = "Weather", InstanceKey = nwsKey, EventId = $"{nwsKey}:{(int)WarningTone.Orange}",
            Title = "Wind Advisory", Body = "Strong winds expected.", Category = BrimDeck.Core.Notices.NoticeCategory.Warning,
            Level = BrimDeck.Core.Notices.NoticeLevel.Glow, CreatedAt = Now.AddMinutes(5), Glow = BrimDeck.Core.Notices.NoticeTones.Warning, Ink = BrimDeck.Core.Notices.NoticeTones.Warning
        };
        var r1 = hub.Receive(modInput, Now);
        hub.MarkViewed(r1.Notice!.Id);
        var r2 = hub.Receive(sevInput, Now.AddMinutes(5));
        var r3 = hub.Receive(sevInput, Now.AddMinutes(6));
        check("P4b: HeFeng supersedes array transfers same-level updates, backfills tones, and NWS tone-only escalation re-presents while retries dedup",
            s1 == WarningSeen.New && m1
            && s2SameExp == WarningSeen.Known && m2SameExp
            && s2 == WarningSeen.Extended && m2
            && s3 == WarningSeen.New && m3
            && !lifRec.ContainsKey("id:1|hf-100") && !lifRec.ContainsKey("id:1|hf-100b") && lifRec.ContainsKey("id:1|hf-102")
            && n1 == WarningSeen.New && n2 == WarningSeen.New && lifTones["id:2|nws|Wind Advisory|NWS Seattle WA"] == WarningTone.Orange
            && bfSeen == WarningSeen.Known && bfMutated && bfSeen2 == WarningSeen.Known && !bfMutated2
            && r1.Receipt == BrimDeck.Core.Notices.NoticeReceipt.Accepted && r1.Present
            && r2.Receipt == BrimDeck.Core.Notices.NoticeReceipt.Updated && r2.Present && !r2.Notice!.Viewed
            && r2.Notice.Glow == BrimDeck.Core.Notices.NoticeTones.Warning && r2.Notice.Ink == BrimDeck.Core.Notices.NoticeTones.Warning
            && r3.Receipt == BrimDeck.Core.Notices.NoticeReceipt.Duplicate && !r3.Present);
    }

    private static void English(Action<string, bool> check)
    {
        var forecast = Snapshot();
        forecast.Summary = "今天多云";
        var sentence = WeatherSummary.Sentence(forecast, Now, TemperatureUnit.Celsius);
        check("The English forecast omits the Chinese service sentence",
            sentence.Length > 0 && !sentence.Contains(forecast.Summary, StringComparison.Ordinal));
    }

    private static void Settings(Action<string, bool> check)
    {
        int smooth = WeatherPlan.HeFengPerDay(MemoryMode.Smooth), balanced = WeatherPlan.HeFengPerDay(MemoryMode.Balanced), saver = WeatherPlan.HeFengPerDay(MemoryMode.Saver);
        Console.WriteLine($"QWeather requests a day: smooth {smooth}, balanced {balanced}, saver {saver}");
        check("Background plan: QWeather daily requests stay under monthly quota and scale Saver < Balanced < Smooth",
            smooth * 31 < 50_000 && saver < balanced && balanced < smooth && WeatherPlan.Interval(MemoryMode.Saver, "hefeng") == TimeSpan.FromMinutes(30));

        // #496: a second locating of the same place (a position some hundred metres off, a name looked up offline) is not a move.
        var here = new City("余杭区 · 杭州市 · 浙江省 · 中国", 30.4210, 120.2990);
        check("Background plan: two locatings of one place are the same place, a town away is not",
            WeatherPlan.SamePlace(here, here with { Latitude = 30.4250, Longitude = 120.3030 })
            && WeatherPlan.SamePlace(here, new City("当前位置", 30.4200, 120.2980))
            && !WeatherPlan.SamePlace(here, here with { Latitude = 30.2741, Longitude = 120.1551 })
            && !WeatherPlan.SamePlace(here, null) && !WeatherPlan.SamePlace(null, null));
        var interval = WeatherPlan.Interval(MemoryMode.Balanced, "hefeng");
        var retries = Enumerable.Range(1, 6).Select(n => WeatherPlan.Retry(n, interval).TotalMinutes).ToArray();
        check("Background plan: a pass without new data is retried after 2, 4, 8 minutes, then at the interval",
            retries.SequenceEqual([2, 4, 8, 15, 15, 15]) && WeatherPlan.Retry(1000, interval) == interval
            && WeatherPlan.Retry(3, WeatherPlan.Interval(MemoryMode.Saver, "hefeng")) == TimeSpan.FromMinutes(8));

        var one = SettingsMigrations.Read("""{"AppVersion":"1.4.0-alpha.1","WeatherWidth":660,"WeatherHeight":360,"Weather":{"CitySources":{"auto":"hefeng","city/x":"hefeng"},"MutedWarningCities":["auto"],"CompactGlyph":false,"HeFengDailyLimit":10}}""");
        var openMeteo = SettingsMigrations.Read("""{"Weather":{"Source":"openmeteo"}}""");
        var openMeteoCities = SettingsMigrations.Read("""{"AppVersion":"1.4.0-alpha.1","Weather":{"CitySources":{"auto":"openmeteo","city/x":"openmeteo"}}}""");
        var partly = SettingsMigrations.Read("""{"AppVersion":"1.4.0-alpha.1","WeatherCities":[{"Name":"a","Latitude":1,"Longitude":1},{"Name":"b","Latitude":2,"Longitude":2}],"Weather":{"CitySources":{"city/a":"hefeng"}}}""");
        var mixed = SettingsMigrations.Read("""{"AppVersion":"1.4.0-alpha.1","WeatherWidth":700,"WeatherHeight":360,"Weather":{"CitySources":{"auto":"openmeteo","city/x":"hefeng"},"MutedWarningCities":["city/x"]}}""");
        check("Weather settings migration: consolidates uniform/mixed CitySources, retires standalone openmeteo, and migrates muted warnings",
            one.Weather.Source == "hefeng" && !one.Weather.Warnings && one.WeatherWidth == 760 && one.WeatherHeight == 350
            && openMeteo.Weather.Source == WeatherSettings.AutoSource && openMeteoCities.Weather.Source == WeatherSettings.AutoSource
            && partly.Weather.Source == WeatherSettings.AutoSource && mixed.Weather.Source == WeatherSettings.AutoSource && mixed.Weather.Warnings && mixed.WeatherWidth == 700);

        var trial = SettingsMigrations.Read("""{"AppVersion":"1.4.0-alpha.1","WeatherWidth":760,"WeatherHeight":330,"Profiles":[{"Values":{"WeatherWidth":660,"WeatherHeight":360}}]}""");
        var chosen = SettingsMigrations.Read("""{"AppVersion":"1.4.0-alpha.1","WeatherLayout":2,"WeatherWidth":760,"WeatherHeight":330}""");
        var noLocation = SettingsMigrations.Read("""{"Weather":{"UseLocation":false},"WeatherCities":[{"Name":"朝阳区 · 北京市","Latitude":39.9,"Longitude":116.4}],"WeatherSelected":-1}""");
        check("Weather settings migration: upgrades trial default size in profiles, keeps WeatherLayout=2 user size, and selects first city when location is off",
            trial.WeatherWidth == 760 && trial.WeatherHeight == 350 && trial.Profiles[0].Values?["WeatherHeight"]?.GetValue<double>() == 350
            && chosen.WeatherHeight == 330 && noLocation.WeatherSelected == 0
            && new WeatherSettings().SourceFor(new City("杭州", 30.27, 120.15)) == WeatherSettings.AutoSource);
    }
}
