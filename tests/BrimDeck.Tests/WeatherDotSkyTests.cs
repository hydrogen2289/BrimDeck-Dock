using System.Globalization;
using System.Text.Json;
using BrimDeck.Core;

internal static class WeatherDotSkyTests
{
    public static void Run(Action<string, bool> check)
    {
        // 1. WMO codes resolve to the phenomena the sky and the glyphs draw
        static WeatherPhenomenon P(int code, double? wind = null, double? temp = null) => WeatherPhenomenon.Resolve(code, windKmh: wind, tempC: temp);
        check("DotSky: WMO codes resolve to their clouds, precipitation, obscuration, wind, and heat",
            P(0, 10, 24) is { CloudCover: 0, HasPrecipitation: false, Thermal: WeatherThermalState.Normal, WindLevel: 0 }
            && P(0, 10, 36).Thermal == WeatherThermalState.Hot && P(0, 50, 22).WindLevel >= 0.35
            && P(2).CloudCover is > 0.34 and < 0.78 && P(3).CloudCover >= 0.74
            && P(5).Obscuration == WeatherObscuration.Haze && P(7).Obscuration == WeatherObscuration.Dust
            && P(18).WindLevel >= 0.85 && P(45).Obscuration == WeatherObscuration.Fog
            && P(53) is { PrecipKind: WeatherPrecipKind.Rain, PrecipIntensity: < 0.5 } && P(63).PrecipKind == WeatherPrecipKind.Rain
            && P(68).PrecipKind == WeatherPrecipKind.Sleet && P(73).PrecipKind == WeatherPrecipKind.Snow && P(95).HasThunder);

        // 2. Moon phase epoch
        double fullMoon = WeatherDotSky.MoonAge(new DateTimeOffset(2026, 9, 26, 16, 49, 0, TimeSpan.Zero));
        double newMoon = WeatherDotSky.MoonAge(new DateTimeOffset(2026, 9, 26, 16, 49, 0, TimeSpan.Zero).AddDays(14.765));
        check("DotSky: MoonAge returns ~0.5 at full moon and wraps near 0/1 at new moon",
            Math.Abs(fullMoon - 0.5) < 0.001 && (newMoon < 0.02 || newMoon > 0.98));

        // 3. Scene rendering: day sun/birds, night moon/stars, storm rain/bolt, snow, mist, horizon & hills
        var dayGrid = Render(30, 26, 19, Scene(0, 13.0), tick: 0);
        check("DotSky: clear midday renders sun, rays, birds, hills, and horizon",
            dayGrid.Length == 30 * 26
            && dayGrid.Contains(WeatherDotLayer.Sun)
            && dayGrid.Contains(WeatherDotLayer.Ray)
            && dayGrid.Contains(WeatherDotLayer.Bird)
            && dayGrid.Contains(WeatherDotLayer.Hill)
            && dayGrid.Contains(WeatherDotLayer.Horizon)
            && !dayGrid.Contains(WeatherDotLayer.Moon)
            && !dayGrid.Contains(WeatherDotLayer.Star));

        var nightGrid = Render(30, 26, 19, Scene(2, 22.5, moon: 0.25), tick: 1);
        check("DotSky: partly-cloudy night renders moon, moonDark, stars, and clouds",
            nightGrid.Contains(WeatherDotLayer.Moon)
            && nightGrid.Contains(WeatherDotLayer.MoonDark)
            && nightGrid.Contains(WeatherDotLayer.Star)
            && nightGrid.Contains(WeatherDotLayer.Cloud)
            && !nightGrid.Contains(WeatherDotLayer.Sun));

        var stormGrid = Render(30, 26, 19, Scene(95, 15.0), tick: 0);
        check("DotSky: overcast storm hides sun and draws dark clouds, rain, lightning bolt, and wind",
            !stormGrid.Contains(WeatherDotLayer.Sun)
            && stormGrid.Contains(WeatherDotLayer.CloudDark)
            && stormGrid.Contains(WeatherDotLayer.Rain)
            && stormGrid.Contains(WeatherDotLayer.Bolt)
            && stormGrid.Contains(WeatherDotLayer.Wind));

        var snowGrid = Render(30, 26, 19, Scene(73, 10.0), tick: 4);
        var mistGrid = Render(30, 26, 19, Scene(45, 8.0), tick: 2);
        var heatGrid = Render(30, 26, 19, Scene(0, 14.0, temp: 38), tick: 1);
        check("DotSky: snow, mist, and heat render their dedicated layers",
            snowGrid.Contains(WeatherDotLayer.Snow)
            && mistGrid.Contains(WeatherDotLayer.Fog)
            && heatGrid.Contains(WeatherDotLayer.Heat));

        // The sun follows the day's sunrise and sunset, not fixed hours.
        var beforeRise = Render(30, 26, 19, Scene(0, 6.5, sunrise: 7.2, sunset: 17.5), tick: 0);
        var afterRise = Render(30, 26, 19, Scene(0, 6.5, sunrise: 5.4, sunset: 19.8), tick: 0);
        var summerEvening = Render(30, 26, 19, Scene(0, 19.6, sunrise: 5.4, sunset: 19.8), tick: 0);
        check("DotSky: day and night follow the given sunrise and sunset",
            !beforeRise.Contains(WeatherDotLayer.Sun) && beforeRise.Contains(WeatherDotLayer.Moon)
            && afterRise.Contains(WeatherDotLayer.Sun) && summerEvening.Contains(WeatherDotLayer.Sun));

        // Deterministic animation progression in a reused buffer
        var rain = Scene(63, 12.0);
        var buf = new WeatherDotLayer[30 * 26];
        WeatherDotSky.RenderScene(30, 26, 19, in rain, 0, buf);
        var f0 = buf.ToArray();
        WeatherDotSky.RenderScene(30, 26, 19, in rain, 3, buf);
        var f3 = buf.ToArray();
        WeatherDotSky.RenderScene(30, 26, 19, in rain, 3, buf);
        check("DotSky: advancing tick animates the scene, and the same tick draws the same frame",
            !f0.SequenceEqual(f3) && buf.SequenceEqual(f3));

        // 5. Hourly 3-hour slot selection & daily range planning
        var localNow = new DateTimeOffset(2026, 11, 30, 22, 34, 0, TimeSpan.FromHours(8));
        var snap = new WeatherSnapshot
        {
            Name = "新加坡",
            Today = "2026-11-30",
            FetchedAt = localNow,
            Current = new CurrentPart { Temperature = 26, FeelsLike = 32, WindKmh = 6, Code = 2, IsDay = false },
            Hours = Enumerable.Range(0, 24).Select(i =>
            {
                var t = new DateTime(2026, 11, 30, 22, 0, 0).AddHours(i);
                return new HourPoint { Time = t.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture), Temperature = 26 + (i % 4), Code = i % 2 == 0 ? 2 : 61, RainProb = 22 };
            }).ToArray(),
            Days =
            [
                new DayPoint { Date = "2026-11-29", LowC = 23, HighC = 28, Code = 3 },
                new DayPoint { Date = "2026-11-30", LowC = 25, HighC = 30, Code = 61 },
                new DayPoint { Date = "2026-12-01", LowC = 25, HighC = 30, Code = 95 },
                new DayPoint { Date = "2026-12-02", LowC = 25, HighC = 30, Code = 61 },
            ]
        };
        var slots = WeatherDotSky.SelectHourlySlots(snap, localNow, count: 6, stepHours: 3, nowLabel: "现在");
        check("DotSky: hourly selector returns 6 slots at 3h intervals starting with now",
            slots.Length == 6
            && slots[0].Label == "现在" && slots[0].Time is null
            && slots[1].Label == "01" && slots[1].Time == new DateTime(2026, 12, 1, 1, 0, 0)
            && slots[2].Label == "04"
            && slots[3].Label == "07"
            && slots[4].Label == "10"
            && slots[5].Label == "13");

        var daily = WeatherDotSky.SelectDailyRows(snap, localNow, maxDays: 3);
        check("DotSky: daily planner skips past history days and computes shared temperature scale",
            daily.Rows.Length == 3
            && daily.Rows[0].Label == "今天" && daily.Rows[0].IsToday
            && daily.Rows[1].Label == "明天" && !daily.Rows[1].IsToday
            && daily.Rows[2].Label == "周三"
            && daily.ScaleLow == 25 && daily.ScaleHigh == 30 && daily.Span == 5);

        // 5b. Crossing midnight uses localNow.Date instead of stale snapshot.Today
        var afterMidnight = new DateTimeOffset(2026, 12, 1, 0, 5, 0, TimeSpan.FromHours(8));
        var midnightDaily = WeatherDotSky.SelectDailyRows(snap, afterMidnight, maxDays: 3);
        check("DotSky: daily planner follows localNow.Date after midnight even when snapshot.Today is stale",
            midnightDaily.Rows.Length == 2
            && midnightDaily.Rows[0].Date == "2026-12-01" && midnightDaily.Rows[0].Label == "今天" && midnightDaily.Rows[0].IsToday
            && midnightDaily.Rows[1].Date == "2026-12-02" && midnightDaily.Rows[1].Label == "明天" && !midnightDaily.Rows[1].IsToday);

        // 5c. Wide temperature span (>20C) preserves full scale and maps onto bounded cells
        var wideSnap = new WeatherSnapshot
        {
            Name = "哈尔滨",
            Today = "2026-11-30",
            FetchedAt = localNow,
            Current = new CurrentPart { Temperature = 14, Code = 0, IsDay = true },
            Days =
            [
                new DayPoint { Date = "2026-11-30", LowC = -10, HighC = 0, Code = 73 },
                new DayPoint { Date = "2026-12-01", LowC = 5, HighC = 15, Code = 2 },
                new DayPoint { Date = "2026-12-02", LowC = 12, HighC = 20, Code = 0 },
            ]
        };
        var wideDaily = WeatherDotSky.SelectDailyRows(wideSnap, localNow, maxDays: 3);
        var day1Cells = WeatherDotSky.PlanRangeBar(wideDaily.ScaleLow, wideDaily.Span, -10, 0, null);
        var day3Cells = WeatherDotSky.PlanRangeBar(wideDaily.ScaleLow, wideDaily.Span, 12, 20, 14);
        var narrowCells = WeatherDotSky.PlanRangeBar(25, 5, 25, 30, 26);
        check("DotSky: wide temperature spans keep full span and scale onto bounded range bar cells",
            wideDaily.ScaleLow == -10 && wideDaily.ScaleHigh == 20 && wideDaily.Span == 30
            && day1Cells.Count == 21 && day1Cells.LowIndex == 0 && day1Cells.HighIndex == 7
            && day3Cells.Count == 21 && day3Cells.LowIndex == 15 && day3Cells.HighIndex == 20 && day3Cells.NowIndex == 16
            && narrowCells.Count == 6 && narrowCells.LowIndex == 0 && narrowCells.HighIndex == 5 && narrowCells.NowIndex == 1);

        // 6. WeatherSettings persistence, Copy, and Normalize clamping
        var ws = new WeatherSettings { Style = WeatherViewStyle.DotMatrix };
        var copied = ws.Copy();
        var roundTrip = JsonSerializer.Deserialize<WeatherSettings>(JsonSerializer.Serialize(ws))!;
        var bad = new WeatherSettings { Style = (WeatherViewStyle)99 };
        bad.Normalize();
        check("DotSky: WeatherSettings Copy, JSON round-trip, and Normalize handle style fields cleanly",
            copied.Style == WeatherViewStyle.DotMatrix
            && roundTrip.Style == WeatherViewStyle.DotMatrix
            && bad.Style == WeatherViewStyle.Standard);

        // 7. City clock only shown for different time zones (avoid duplicating island toolbar clock)
        check("DotSky: city clock hides in same timezone and shows in different timezone",
            !WeatherDotSky.ShouldShowCityClock(new DateTimeOffset(2026, 11, 30, 22, 34, 0, TimeSpan.FromHours(8)), TimeSpan.FromHours(8))
            && WeatherDotSky.ShouldShowCityClock(new DateTimeOffset(2026, 11, 30, 14, 34, 0, TimeSpan.Zero), TimeSpan.FromHours(8)));

        // 8. Independent Classic vs DotMatrix expanded panel sizes & normalization
        var ds = new DeckSettings();
        ds.Normalize();
        var classicSize = DeckPages.Size(ds, DeckPage.Weather);
        ds.Weather.Style = WeatherViewStyle.DotMatrix;
        var dotSize = DeckPages.Size(ds, DeckPage.Weather);
        DeckPages.SetSize(ds, DeckPage.Weather, 700, 240);
        var updatedDot = DeckPages.Size(ds, DeckPage.Weather);
        ds.Weather.Style = WeatherViewStyle.Standard;
        var preservedClassic = DeckPages.Size(ds, DeckPage.Weather);
        ds.WeatherDotWidth = 9999; ds.WeatherDotHeight = 10;
        ds.Normalize();
        check("DotSky: Weather page keeps independent Classic (760x350) and DotMatrix (650x250) dimensions and clamps",
            classicSize == (760, 350)
            && dotSize == (650, 250)
            && updatedDot == (700, 240)
            && preservedClassic == (760, 350)
            && ds.WeatherDotWidth == 1200 && ds.WeatherDotHeight == 140);

        // 9. Every built-in theme resolves valid colors, motion pace, and surface luminance (day & night)
        bool allThemesValid = PanelThemes.BuiltIns.Count >= 11;
        foreach (var entry in PanelThemes.BuiltIns)
        {
            foreach (var dl in new[] { DaylightLook.Day, DaylightLook.Night })
            {
                var pal = PanelThemes.Resolve(entry, dl);
                if (pal.Surface.A == 0 || pal.Motion.Pace <= 0 || pal["textPrimary"].A == 0 || pal["accent"].A == 0 || pal["hairline"].A == 0 || pal["ringTrack"].A == 0 || pal["indicator"].A == 0)
                    allThemesValid = false;
            }
        }
        check("DotSky: all built-in panel themes provide valid palette tokens and positive motion pace", allThemesValid);

        // 10. Theme-derived WeatherDotThemeColors preserves theme hue and contrast across every built-in theme (day & night)
        bool allDotPalettesValid = PanelThemes.BuiltIns.Count >= 10;
        foreach (var entry in PanelThemes.BuiltIns)
        {
            foreach (var dl in new[] { DaylightLook.Day, DaylightLook.Night })
            {
                var pal = PanelThemes.Resolve(entry, dl);
                var c = WeatherDotThemeColors.From(pal, 1.0);
                var surfaceStops = pal.SurfaceStops;
                var wellStops = surfaceStops.Select(s => c.WellBg.Over(s)).Distinct().ToArray();
                bool skyOk =
                    c.Sun.MinimumContrast(wellStops) >= 3.0
                    && c.Rain.MinimumContrast(wellStops) >= 3.0
                    && c.Snow.MinimumContrast(wellStops) >= 3.0
                    && c.Moon.MinimumContrast(wellStops) >= 4.4
                    && c.Star.MinimumContrast(wellStops) >= 3.0
                    && c.Cloud.MinimumContrast(wellStops) >= 3.0
                    && c.Dust.MinimumContrast(wellStops) >= 2.9;
                bool surfaceOk =
                    c.Glyphs.Sun.MinimumContrast(surfaceStops) >= 3.0
                    && c.Glyphs.Rain.MinimumContrast(surfaceStops) >= 3.0
                    && c.Glyphs.Snow.MinimumContrast(surfaceStops) >= 3.0
                    && c.Glyphs.Moon.MinimumContrast(surfaceStops) >= 4.4
                    && c.Glyphs.Star.MinimumContrast(surfaceStops) >= 3.0
                    && c.Glyphs.Cloud.MinimumContrast(surfaceStops) >= 3.0
                    && c.Glyphs.Dust.MinimumContrast(surfaceStops) >= 2.9
                    && c.BarSun.MinimumContrast(surfaceStops) >= 2.9
                    && c.BarRain.MinimumContrast(surfaceStops) >= 2.9
                    && c.BarCloud.MinimumContrast(surfaceStops) >= 2.7
                    && c.BarDust.MinimumContrast(surfaceStops) >= 2.9;
                var barOffRef = c.BarOff.Over(pal.SurfaceStops[0]);
                bool distinctOk =
                    ThemeColor.Difference(c.Cloud, c.CloudDark) >= 0.04
                    && ThemeColor.Difference(c.Cloud, c.Off.Over(c.WellRef)) >= 0.12
                    && ThemeColor.Difference(c.Hill, c.Off.Over(c.WellRef)) >= 0.06
                    && ThemeColor.Difference(c.BarRain, barOffRef) >= 0.10
                    && ThemeColor.Difference(c.BarCloud, barOffRef) >= 0.10;
                if (!skyOk || !surfaceOk || !distinctOk) allDotPalettesValid = false;
            }
        }
        check("DotSky: WeatherDotThemeColors meets contrast and layer separation across all built-in themes", allDotPalettesValid);

        // High-transparency (50% and 90% transparency) visual resilience across all built-in themes (day & night).
        bool highTransparencyOk = true;
        foreach (var theme in PanelThemes.BuiltIns)
        {
            foreach (var look in theme.File.Night is not null ? new[] { DaylightLook.Day, DaylightLook.Night } : new[] { DaylightLook.Day })
            {
                var pal = PanelThemes.Resolve(theme, look);
                var c90 = WeatherDotThemeColors.From(pal, surfaceOpacity: 0.10);
                var c50 = WeatherDotThemeColors.From(pal, surfaceOpacity: 0.50);
                var wellStops90 = pal.SurfaceStops.Select(s => c90.WellBg.Over(s)).Distinct().ToArray();
                bool ok90 = c90.BarOff.A >= 0x38
                    && c90.Divider.A >= 0x3C
                    && c90.Glyphs.Fog.A >= 0xC0
                    && c90.TimeInk.MinimumContrast(pal.SurfaceStops) >= 4.2
                    && c90.Glyphs.Cloud.MinimumContrast(pal.SurfaceStops) >= 4.5
                    && c90.Glyphs.CloudDark.MinimumContrast(pal.SurfaceStops) >= 3.2
                    && c90.BarCloud.MinimumContrast(pal.SurfaceStops) >= 4.2
                    && c90.BarSun.MinimumContrast(pal.SurfaceStops) >= 3.8
                    && c90.Sun.MinimumContrast(wellStops90) >= 3.0
                    && c90.Cloud.MinimumContrast(wellStops90) >= 3.0
                    && ThemeColor.Difference(c90.BarCloud, c90.BarOff.Over(pal.SurfaceStops[0])) >= 0.10;
                bool ok50 = c50.BarOff.A >= 0x30 && c50.Divider.A >= 0x30 && c50.Glyphs.Fog.A >= 0xA8;
                if (!ok90 || !ok50) highTransparencyOk = false;
            }
        }
        check("DotSky: WeatherDotThemeColors preserves glyphs, range bars, divider, and time ink at 50%-90% transparency across all themes", highTransparencyOk);

        // Adversarial custom theme: bright input well (#FFFFFF) over a mid-gray surfaceGradient (#6D6D6D) with dark surface (#000000).
        // Sky canvas layers calibrate against composited well stops, while 7x7 glyphs & range bars calibrate independently against SurfaceStops.
        var clashPalette = PanelThemes.Build("clash-gradient", new PanelThemeFile
        {
            Base = "dark",
            Colors = new() { ["surface"] = "#000000", ["popup"] = "#000000", ["input"] = "#FFFFFF", ["accent"] = "#FFFFFF" },
            Effects = new() { SurfaceGradient = ["#6D6D6D", "#6D6D6D"] }
        });
        var clashDot = WeatherDotThemeColors.From(clashPalette, 1.0);
        var clashWellStops = clashPalette.SurfaceStops.Select(s => clashDot.WellBg.Over(s)).Distinct().ToArray();
        check("DotSky: WeatherDotThemeColors keeps sky and surface glyphs legible separately when input well clashes with surfaceGradient",
            clashDot.Rain.MinimumContrast(clashWellStops) >= 3.0
            && clashDot.Glyphs.Rain.MinimumContrast(clashPalette.SurfaceStops) >= 3.0
            && clashDot.BarRain.MinimumContrast(clashPalette.SurfaceStops) >= 3.0
            && clashDot.Cloud.MinimumContrast(clashWellStops) >= 3.0
            && clashDot.Glyphs.Cloud.MinimumContrast(clashPalette.SurfaceStops) >= 3.0);

        var cyber = WeatherDotThemeColors.From(PanelThemes.Resolve(PanelThemes.Find(PanelThemes.Demo, true, []), DaylightLook.Night), 1.0);
        var dracula = WeatherDotThemeColors.From(PanelThemes.Resolve(PanelThemes.Find("dracula", true, []), DaylightLook.Night), 1.0);
        var holiday = WeatherDotThemeColors.From(PanelThemes.Resolve(PanelThemes.Find(PanelThemes.IslandHoliday, false, []), DaylightLook.Day), 1.0);
        var pixel = WeatherDotThemeColors.From(PanelThemes.Resolve(PanelThemes.Find(PanelThemes.PixelBlocks, true, []), DaylightLook.Night), 1.0);
        check("DotSky: WeatherDotThemeColors adapts well, clouds, rain, and sun hues to each theme identity",
            cyber.WellRef.B > cyber.WellRef.R && cyber.Cloud.B > cyber.Cloud.R && cyber.Rain.G > 200 && cyber.Rain.B > 200 && cyber.Rain.R < 80
            && cyber.Sun.R > 200 && cyber.Sun.G > 200 && cyber.WellBg.A < 255
            && dracula.WellRef.B > dracula.WellRef.G && dracula.Rain.B > dracula.Rain.G
            && holiday.IsLight && holiday.WellRef.R > holiday.WellRef.B && holiday.Rain.G > holiday.Rain.R
            && !pixel.IsLight && pixel.Rain.G > 200 && pixel.Rain.G > pixel.Rain.R && pixel.Rain.G > pixel.Rain.B);

        // P2: Exhaustive No-Fake-Weather & Parametric Engine Invariants across all WMO codes, day/night, thermal, unknown, and zero-alloc rendering.
        int?[] allCodes = [null, 0, 1, 2, 3, 5, 6, 7, 9, 10, 18, 34, 38, 45, 47, 48, 51, 53, 55, 56, 57, 61, 63, 65, 66, 67, 68, 69, 71, 73, 75, 77, 80, 81, 82, 85, 86, 95, 96, 97, 99];
        bool invariantsOk = true;
        foreach (var code in allCodes)
        {
            var p = WeatherPhenomenon.Resolve(code);
            if ((p.PrecipKind == WeatherPrecipKind.None) != (p.PrecipIntensity == 0)) invariantsOk = false;
            if ((p.Obscuration == WeatherObscuration.None) != (p.ObscurationDensity == 0)) invariantsOk = false;
            if (p.HasThunder && (p.CloudCover < 0.85 || !p.CloudDark)) invariantsOk = false;
            if (p.HasPrecipitation && p.CloudCover < 0.45) invariantsOk = false;
            foreach (bool isDay in new[] { true, false })
            {
                var g = WeatherDotSky.GlyphGrid(p, isDay);
                if (g.Length != 49) invariantsOk = false;
                bool anyLit = false;
                foreach (var cell in g) if (cell != WeatherDotLayer.Off) anyLit = true;
                if (!anyLit) invariantsOk = false;
            }
        }
        var pClearDay = new WeatherSceneParams(WeatherPhenomenon.Resolve(0, tempC: 22), 13.0, 6.0, 18.0, true, 0.5);
        var gClearDay = Render(46, 24, 18, pClearDay, 0);
        var pHotDay = new WeatherSceneParams(WeatherPhenomenon.Resolve(0, tempC: 38), 14.0, 6.0, 18.0, true, 0.5);
        var pHotNight = new WeatherSceneParams(WeatherPhenomenon.Resolve(0, tempC: 38), 23.0, 6.0, 18.0, false, 0.5);
        var gHotDay = Render(46, 24, 18, pHotDay, 1);
        var gHotNight = Render(46, 24, 18, pHotNight, 1);
        var pCold = new WeatherSceneParams(WeatherPhenomenon.Resolve(0, tempC: -15), 12.0, 7.0, 17.0, true, 0.5);
        var gCold = Render(46, 24, 18, pCold, 0);
        var pStormNoHail = new WeatherSceneParams(WeatherPhenomenon.Resolve(97), 15.0, 6.0, 18.0, true, 0.5);
        var pStormHail = new WeatherSceneParams(WeatherPhenomenon.Resolve(96), 15.0, 6.0, 18.0, true, 0.5);
        var gStormNoHail = Render(46, 24, 18, pStormNoHail, 0);
        var gStormHail = Render(46, 24, 18, pStormHail, 0);
        var pDust = new WeatherSceneParams(WeatherPhenomenon.Resolve(9), 14.0, 6.0, 18.0, true, 0.5);
        var gDust = Render(46, 24, 18, pDust, 2);
        var pRime = new WeatherSceneParams(WeatherPhenomenon.Resolve(48), 8.0, 7.0, 17.0, true, 0.5);
        var gRime = Render(46, 24, 18, pRime, 2);
        var pUnknown = new WeatherSceneParams(WeatherPhenomenon.Resolve((int?)null), 12.0, 6.0, 18.0, true, 0.5);
        var gUnknown = Render(46, 24, 18, pUnknown, 0);
        var pTwilightNight = new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 5.6, 6.0, 18.0, false, 0.5);
        var gTwilightNight = Render(46, 24, 18, pTwilightNight, 0);

        // Zero-allocation proof for span-based parametric RenderScene
        var spanBuf = new WeatherDotLayer[46 * 24];
        WeatherDotSky.RenderScene(46, 24, 18, in pStormHail, 0, spanBuf.AsSpan());
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int t = 0; t < 100; t++)
            WeatherDotSky.RenderScene(46, 24, 18, in pStormHail, t, spanBuf.AsSpan());
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        bool solarOk = WeatherPhenomenon.SolarIsDay(51.5, 0.0, new DateTimeOffset(2026, 6, 21, 12, 0, 0, TimeSpan.Zero))
            && !WeatherPhenomenon.SolarIsDay(51.5, 0.0, new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero))
            && WeatherPhenomenon.SolarIsDay(78.2, 15.6, new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero))
            && !WeatherPhenomenon.SolarIsDay(78.2, 15.6, new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

        check("P2: No-Fake-Weather invariants, daytime-only heat, storm 97 vs 96 hail, dust/rime/unknown, twilight, NOAA solar, and 0B RenderScene alloc",
            invariantsOk
            && !gClearDay.Contains(WeatherDotLayer.Cloud) && !gClearDay.Contains(WeatherDotLayer.Rain) && !gClearDay.Contains(WeatherDotLayer.Fog) && !gClearDay.Contains(WeatherDotLayer.Dust)
            && gHotDay.Contains(WeatherDotLayer.Heat) && !gHotNight.Contains(WeatherDotLayer.Heat)
            && !gCold.Contains(WeatherDotLayer.Bird) && gCold.Contains(WeatherDotLayer.Snow)
            && gStormNoHail.Contains(WeatherDotLayer.Bolt) && gStormNoHail.Contains(WeatherDotLayer.Rain) && !gStormNoHail.Contains(WeatherDotLayer.Snow)
            && gStormHail.Contains(WeatherDotLayer.Bolt) && gStormHail.Contains(WeatherDotLayer.Snow)
            && gDust.Contains(WeatherDotLayer.Dust) && !gDust.Contains(WeatherDotLayer.Fog)
            && gRime.Contains(WeatherDotLayer.Fog) && gRime.Contains(WeatherDotLayer.Snow)
            && gUnknown.Contains(WeatherDotLayer.Horizon) && gUnknown.Contains(WeatherDotLayer.Hill)
            && !gUnknown.Contains(WeatherDotLayer.Sun) && !gUnknown.Contains(WeatherDotLayer.Cloud) && !gUnknown.Contains(WeatherDotLayer.Rain)
            && gTwilightNight.Contains(WeatherDotLayer.Glow) && gTwilightNight.Contains(WeatherDotLayer.Moon) && !gTwilightNight.Contains(WeatherDotLayer.Sun)
            && solarOk
            && (allocAfter - allocBefore) == 0);

        // 8. Global location-aware dot-matrix terrain inference, DEM fusion, weather synergy, and full-theme contrast
        var guiyang = WeatherTerrainAnalyzer.InferOffline("观山湖区 · 贵阳市 · 贵州省 · 中国", 26.618, 106.623);
        var shanghai = WeatherTerrainAnalyzer.InferOffline("浦东新区 · 上海市 · 中国", 31.230, 121.474);
        var qingdao = WeatherTerrainAnalyzer.InferOffline("青岛市 · 山东省 · 中国", 36.067, 120.383);
        var sanya = WeatherTerrainAnalyzer.InferOffline("三亚市 · 海南省 · 中国", 18.252, 109.512);
        var lhasa = WeatherTerrainAnalyzer.InferOffline("拉萨市 · 西藏自治区 · 中国", 29.652, 91.172);
        var fuji = WeatherTerrainAnalyzer.InferOffline("Shizuoka · Fuji · Japan", 35.18, 138.68);
        var kyoto = WeatherTerrainAnalyzer.InferOffline("Kyoto · Japan", 35.01, 135.77);
        var zhangye = WeatherTerrainAnalyzer.InferOffline("张掖市 · 甘肃省 · 中国", 38.93, 100.45);
        var dunhuang = WeatherTerrainAnalyzer.InferOffline("敦煌市 · 酒泉市 · 甘肃省 · 中国", 40.142, 94.662);
        var wuhan = WeatherTerrainAnalyzer.InferOffline("洪山区 · 武汉市 · 湖北省 · 中国", 30.593, 114.305);
        var harbin = WeatherTerrainAnalyzer.InferOffline("哈尔滨市 · 黑龙江省 · 中国", 45.803, 126.535);
        var nairobi = WeatherTerrainAnalyzer.InferOffline("Nairobi · Kenya", -1.292, 36.822);
        var svalbard = WeatherTerrainAnalyzer.InferOffline("Svalbard · Norway", 78.22, 15.65);
        var zhengzhou = WeatherTerrainAnalyzer.InferOffline("郑州市 · 河南省 · 中国", 34.747, 113.625);

        check("Terrain: global offline inference maps 14 worldwide geography & biome archetypes accurately",
            guiyang.Kind == WeatherTerrainKind.KarstHills && guiyang.HasWater && guiyang.HasUrbanLights
            && shanghai.Kind == WeatherTerrainKind.Skyline && shanghai.HasWater && shanghai.HasUrbanLights
            && qingdao.Kind == WeatherTerrainKind.Coastal && qingdao.HasWater
            && sanya.Kind == WeatherTerrainKind.TropicalIsland && sanya.HasWater
            && lhasa.Kind == WeatherTerrainKind.Alpine && lhasa.PermanentSnowCap
            && fuji.Kind == WeatherTerrainKind.Volcanic
            && kyoto.Kind == WeatherTerrainKind.OldTown && kyoto.HasUrbanLights
            && zhangye.Kind == WeatherTerrainKind.CanyonMesa
            && dunhuang.Kind == WeatherTerrainKind.Desert
            && wuhan.Kind == WeatherTerrainKind.LakeRiver && wuhan.HasWater
            && harbin.Kind == WeatherTerrainKind.Forest
            && nairobi.Kind == WeatherTerrainKind.Savanna
            && svalbard.Kind == WeatherTerrainKind.PolarTundra && svalbard.PermanentSnowCap
            && zhengzhou.Kind == WeatherTerrainKind.Plain);

        check("Terrain: match words, not substrings of city names",
            WeatherTerrainAnalyzer.InferOffline("Cambridge · England · United Kingdom", 52.2, 0.12).Kind != WeatherTerrainKind.KarstHills
            && WeatherTerrainAnalyzer.InferOffline("Bayreuth · Bavaria · Germany", 49.94, 11.58).Kind != WeatherTerrainKind.Coastal
            && WeatherTerrainAnalyzer.InferOffline("Blue Ridge · Georgia · United States", 34.86, -84.32).Kind == WeatherTerrainKind.KarstHills
            && WeatherTerrainAnalyzer.InferOffline("Byron Bay · New South Wales · Australia", -28.65, 153.61).Kind == WeatherTerrainKind.Coastal);
        const string albanyName = "Albany · New York · United States";
        var albany = WeatherTerrainAnalyzer.InferOffline(albanyName, 42.65, -73.75);
        var inland = WeatherTerrainAnalyzer.SummarizeDem(Enumerable.Repeat(45.0, 17).ToArray())!;
        check("Terrain: New York state does not imply NYC before or after elevation lookup",
            albany.Kind != WeatherTerrainKind.Skyline && !albany.HasWater
            && WeatherTerrainAnalyzer.FuseWithDem(albany, albanyName, 42.65, -73.75, inland).Kind != WeatherTerrainKind.Skyline
            && WeatherTerrainAnalyzer.InferOffline("New York City · New York · United States", 40.71, -74.01)
                is { Kind: WeatherTerrainKind.Skyline, HasWater: true }
            && WeatherTerrainAnalyzer.InferOffline("余杭区 · 杭州市 · 浙江省 · 中国", 30.3, 120.0).Kind == WeatherTerrainKind.LakeRiver
            && WeatherTerrainAnalyzer.InferOffline("Hilo · Hawaii · United States", 19.7, -155.1).Kind == WeatherTerrainKind.TropicalIsland);

        // DEM parsing, CityKey coordinate extraction, and DEM fusion for arbitrary unknown coordinates
        var demJson = "{\"elevation\":[12,0,0,0,80,140,120,0,0,0,0,220,310,250,0,0,0]}";
        var demCoast = WeatherTerrainService.ParseElevationJson(demJson);
        var unknownTropical = WeatherTerrainAnalyzer.Resolve(WeatherDotBackdropMode.Auto, "Small Town", 16.5, 108.2, demCoast);
        var unknownTemperate = WeatherTerrainAnalyzer.Resolve(WeatherDotBackdropMode.Auto, "Small Town", 42.5, 140.2, demCoast);
        var demHighJson = "{\"elevation\":[3650,3700,3900,4500,5020,4600,3800,3720,3680,3800,4100,4800,5100,4900,4000,3900,3750]}";
        var demAlpine = WeatherTerrainService.ParseElevationJson(demHighJson);
        var unknownAlpine = WeatherTerrainAnalyzer.Resolve(WeatherDotBackdropMode.Auto, "Remote Valley", 30.1, 92.3, demAlpine);
        bool coordsOk = WeatherTerrainAnalyzer.TryParseCoordsFromCityKey("city/%E8%B4%B5%E9%98%B3/26.618/106.623/101260101|auto", out double pLat, out double pLon)
            && Math.Abs(pLat - 26.618) < 1e-6 && Math.Abs(pLon - 106.623) < 1e-6
            && !WeatherTerrainAnalyzer.TryParseCoordsFromCityKey("weathercn:101260101", out _, out _);
        string elevUrl = WeatherTerrainService.BuildElevationUrl(26.618, 106.623);

        check("Terrain: DEM parsing, Open-Meteo elevation URL, CityKey coords, and DEM fusion work for unknown places",
            demCoast is { SeaPoints: >= 6 }
            && unknownTropical.Kind == WeatherTerrainKind.TropicalIsland && unknownTropical.HasWater && unknownTropical.HasDem
            && unknownTemperate.Kind == WeatherTerrainKind.Coastal && unknownTemperate.HasWater
            && demAlpine is { ReliefMeters: >= 1000 }
            && unknownAlpine.Kind == WeatherTerrainKind.Alpine && unknownAlpine.PermanentSnowCap && unknownAlpine.RidgePacked != 0
            && coordsOk
            && elevUrl.StartsWith("https://api.open-meteo.com/v1/elevation?latitude=", StringComparison.Ordinal)
            && elevUrl.Split(',').Length == 33);

        // Render all 15 terrain kinds: height ceiling respected, 0B allocation, weather/night/fog/snow synergy, and edge sizes
        bool allTerrainsOk = true;
        var tBuf = new WeatherDotLayer[46 * 22];
        const int tCols = 36, tRows = 22, tHz = 16;
        int maxH = Math.Clamp((tHz - 3) / 3, 2, 5);
        foreach (WeatherDotBackdropMode mode in Enum.GetValues<WeatherDotBackdropMode>())
        {
            if (mode == WeatherDotBackdropMode.Auto) continue;
            var prof = WeatherTerrainProfile.ForPreset(mode, seed: 42);
            var clearScene = new WeatherSceneParams(WeatherPhenomenon.Unknown, 22.0, 6.0, 18.0, false, 0.5) { Terrain = prof };
            WeatherDotSky.RenderScene(tCols, tRows, tHz, in clearScene, tick: 0, tBuf.AsSpan(0, tCols * tRows));
            for (int y = 0; y < tHz - maxH; y++)
                for (int x = 0; x < tCols; x++)
                    if (tBuf[y * tCols + x] != WeatherDotLayer.Off) allTerrainsOk = false;
            bool hasTerrainDot = false;
            for (int y = tHz - maxH; y <= tHz; y++)
                for (int x = 0; x < tCols; x++)
                    if (tBuf[y * tCols + x] != WeatherDotLayer.Off) hasTerrainDot = true;
            if (!hasTerrainDot) allTerrainsOk = false;
        }

        // Edge-size safety sweep across all 15 terrains x seeds x snowy
        int[] edgeCols = [10, 18, 30, 46];
        int[] edgeRows = [8, 12, 16];
        byte[] edgeSeeds = [0, 73, 255];
        foreach (var kind in Enum.GetValues<WeatherTerrainKind>())
            foreach (int ec in edgeCols)
                foreach (int er in edgeRows)
                {
                    int ehz = Math.Clamp(er - 3, 4, er - 1);
                    foreach (byte seed in edgeSeeds)
                        foreach (bool snowy in new[] { false, true })
                        {
                            var prof = new WeatherTerrainProfile(kind, seed, 3, (byte)(seed % 3), true, true, snowy, 1200, WeatherTerrainProfile.RidgeValidBit);
                            var sc = new WeatherSceneParams(snowy ? WeatherPhenomenon.Resolve(73) : WeatherPhenomenon.Resolve(0), 21.0, 6.0, 18.0, false, 0.4) { Terrain = prof };
                            WeatherDotSky.RenderScene(ec, er, ehz, in sc, tick: 3, tBuf.AsSpan(0, ec * er));
                        }
                }

        // Skyline night lights ON at night, OFF at midday; Coastal lighthouse ON in daytime fog; Zero-alloc proof with terrain
        var skyProfile = WeatherTerrainProfile.ForPreset(WeatherDotBackdropMode.Skyline);
        var skyDay = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 13.0, 6.0, 18.0, true, 0.5) { Terrain = skyProfile }, 0);
        var skyNight = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 22.0, 6.0, 18.0, false, 0.5) { Terrain = skyProfile }, 0);
        var coastProfile = WeatherTerrainProfile.ForPreset(WeatherDotBackdropMode.Coastal);
        var coastFog = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Resolve(45), 11.0, 6.0, 18.0, true, 0.5) { Terrain = coastProfile }, 0);
        var snowKarst = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Resolve(73), 10.0, 6.0, 18.0, true, 0.5) { Terrain = guiyang }, 0);

        var tAllocScene = new WeatherSceneParams(WeatherPhenomenon.Resolve(63), 21.0, 6.0, 18.0, false, 0.5) { Terrain = skyProfile };
        WeatherDotSky.RenderScene(36, 22, 16, in tAllocScene, 0, tBuf.AsSpan(0, 36 * 22));
        long tAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 60; i++) WeatherDotSky.RenderScene(36, 22, 16, in tAllocScene, i, tBuf.AsSpan(0, 36 * 22));
        long tAlloc1 = GC.GetAllocatedBytesForCurrentThread();

        // Full built-in theme + 90% high-transparency contrast check for Water & AccentLit
        bool terrainThemeOk = true;
        foreach (var builtIn in PanelThemes.BuiltIns)
        {
            var pal = PanelThemes.Resolve(builtIn);
            foreach (double op in new[] { 1.0, 0.10 })
            {
                var tc = WeatherDotThemeColors.From(pal, op);
                double waterC = ThemeColor.Contrast(tc.Water.Over(tc.WellRef), tc.WellRef);
                double litC = ThemeColor.Contrast(tc.AccentLit.Over(tc.WellRef), tc.WellRef);
                if (waterC < 2.0 || litC < 3.0) terrainThemeOk = false;
            }
        }

        // DEM and coordinate robustness invariants (-0.00 normalization, nodata/sparse rings, flat DEM RidgeValidBit, NaN/out-of-range)
        string gkZero = WeatherTerrainService.GridKey(-0.01, -0.01);
        string gkNan = WeatherTerrainService.GridKey(double.NaN, double.PositiveInfinity);
        double[] nodata = [100, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999, -9999];
        double[] tooFew = [100, 110, 120, 130, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN];
        double[] flatDem = Enumerable.Repeat(120.0, 17).ToArray();
        var demFlat = WeatherTerrainAnalyzer.SummarizeDem(flatDem);
        var flatProfile = WeatherTerrainAnalyzer.FuseWithDem(
            new WeatherTerrainProfile(WeatherTerrainKind.Alpine, 1, 2, 0, false, false, false, WeatherTerrainProfile.UnknownElevation, 0),
            "Test", 30.0, 100.0, demFlat!);
        var badDem = new WeatherTerrainDem(double.NaN, 0, 100, double.PositiveInfinity, 0, 0, 0);
        var outCoordProfile = WeatherTerrainAnalyzer.InferOffline("OutCoordCity", 999.0, -999.0);
        string urlNan = WeatherTerrainService.BuildElevationUrl(double.NaN, double.PositiveInfinity);

        check("Terrain: all 15 backdrops obey height ceiling, edge sizes, 0B alloc, weather/night/fog/snow synergy, full-theme contrast, and DEM edge invariants",
            allTerrainsOk
            && !skyDay.Contains(WeatherDotLayer.AccentLit) && skyNight.Contains(WeatherDotLayer.AccentLit) && skyNight.Contains(WeatherDotLayer.Water)
            && coastFog.Contains(WeatherDotLayer.AccentLit) && coastFog.Contains(WeatherDotLayer.Water)
            && snowKarst.Contains(WeatherDotLayer.Snow) && snowKarst.Contains(WeatherDotLayer.Water)
            && (tAlloc1 - tAlloc0) == 0
            && terrainThemeOk
            && gkZero == "v1|0.00,0.00" && !gkZero.Contains("-0.00", StringComparison.Ordinal)
            && !gkNan.Contains("NaN", StringComparison.Ordinal) && !gkNan.Contains("Infinity", StringComparison.Ordinal)
            && WeatherTerrainAnalyzer.SummarizeDem(nodata) is null && WeatherTerrainAnalyzer.SummarizeDem(tooFew) is null
            && flatProfile.HasDem && flatProfile.SampleRidge(0) == 0 && WeatherTerrainProfile.Default.SampleRidge(0) == -1
            && WeatherTerrainService.ParseElevationJson(null) is null && WeatherTerrainService.ParseElevationJson("") is null
            && outCoordProfile.Kind == WeatherTerrainKind.Plain
            && WeatherTerrainAnalyzer.FuseWithDem(outCoordProfile, "OutCoordCity", 30.0, 100.0, badDem) == outCoordProfile
            && !urlNan.Contains("NaN", StringComparison.Ordinal) && !urlNan.Contains("Infinity", StringComparison.Ordinal));

        // Compact sun preservation, new-moon no reflection, CanyonMesa DEM modulation, monochrome water contrast.
        var alpineSeed2 = WeatherTerrainProfile.ForPreset(WeatherDotBackdropMode.Alpine, seed: 2);
        var compactClassic = Render(24, 12, 7, new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 12.0, 6.0, 18.0, true, 0.5), 0);
        var compactAlpine = Render(24, 12, 7, new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 12.0, 6.0, 18.0, true, 0.5) { Terrain = alpineSeed2 }, 0);
        bool compactSunPreserved = true;
        for (int i = 0; i < 24 * 7; i++)
            if (compactClassic[i] == WeatherDotLayer.Sun && compactAlpine[i] != WeatherDotLayer.Sun)
                compactSunPreserved = false;

        var lakeProfile = WeatherTerrainProfile.ForPreset(WeatherDotBackdropMode.LakeRiver);
        var newMoonLake = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 0.0, 6.0, 18.0, false, 0.0) { Terrain = lakeProfile }, 0);
        var fullMoonLake = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Resolve(0), 0.0, 6.0, 18.0, false, 0.5) { Terrain = lakeProfile }, 0);
        foreach (double hour in new[] { 5.5, 18.5 })
        {
            var twilight = Render(36, 22, 16, Scene(0, hour, moon: 0) with { Terrain = skyProfile }, 0);
            var water = twilight.AsSpan(16 * 36, 36);
            check($"Terrain: twilight at {hour} keeps the glow without a new-moon reflection",
                water.Contains(WeatherDotLayer.Glow) && !water.Contains(WeatherDotLayer.Moon));
        }
        bool newMoonWaterLit = false, fullMoonWaterLit = false;
        for (int x = 0; x < 36; x++)
        {
            if (newMoonLake[16 * 36 + x] == WeatherDotLayer.Moon) newMoonWaterLit = true;
            if (fullMoonLake[16 * 36 + x] == WeatherDotLayer.Moon) fullMoonWaterLit = true;
        }

        ulong lowRidge = WeatherTerrainProfile.RidgeValidBit;
        ulong highRidge = WeatherTerrainProfile.RidgeValidBit;
        for (int s = 0; s < 16; s++) highRidge |= 7UL << (s * 3);
        var mesaLow = WeatherTerrainProfile.ForPreset(WeatherDotBackdropMode.CanyonMesa, 42) with { ElevationMeters = 1200, RidgePacked = lowRidge };
        var mesaHigh = WeatherTerrainProfile.ForPreset(WeatherDotBackdropMode.CanyonMesa, 42) with { ElevationMeters = 1200, RidgePacked = highRidge };
        var gMesaLow = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Unknown, 12.0, 6.0, 18.0, true, 0.5) { Terrain = mesaLow }, 0);
        var gMesaHigh = Render(36, 22, 16, new WeatherSceneParams(WeatherPhenomenon.Unknown, 12.0, 6.0, 18.0, true, 0.5) { Terrain = mesaHigh }, 0);
        bool mesaDiffers = !gMesaLow.AsSpan().SequenceEqual(gMesaHigh.AsSpan());
        bool mesaUnderCeiling = true;
        for (int y = 0; y < 16 - 5; y++)
            for (int x = 0; x < 36; x++)
                if (gMesaLow[y * 36 + x] != WeatherDotLayer.Off || gMesaHigh[y * 36 + x] != WeatherDotLayer.Off)
                    mesaUnderCeiling = false;

        var monoTheme = new PanelThemeInfo("custom-mono", PanelThemeKind.Custom, new PanelThemeFile
        {
            Colors = new Dictionary<string, string>
            {
                ["surface"] = "#080808",
                ["popup"] = "#080808",
                ["fill"] = "#080808",
                ["input"] = "#232323",
                ["accent"] = "#5D5D5D",
                ["textPrimary"] = "#EAEAEA",
                ["textSecondary"] = "#A8A8A8",
                ["textTertiary"] = "#787878",
                ["caution"] = "#D0B060"
            }
        }, null, null);
        var monoPal = PanelThemes.Resolve(monoTheme);
        var monoDot = WeatherDotThemeColors.From(monoPal, 1.0);
        bool monoWaterOk = ThemeColor.Contrast(monoDot.Water.Over(monoDot.WellRef), monoDot.WellRef) >= 2.2
            && ThemeColor.Difference(monoDot.Water, monoDot.Hill) >= 0.04;

        check("Terrain: compact sun preserved, new-moon no reflection, CanyonMesa DEM boost, monochrome water distinction",
            compactSunPreserved && !newMoonWaterLit && fullMoonWaterLit && mesaDiffers && mesaUnderCeiling && monoWaterOk);

        // Non-finite celestial and extreme range-bar overflow invariants.
        var nonFiniteScene = new WeatherSceneParams(WeatherPhenomenon.Resolve(0), double.NaN, double.PositiveInfinity, double.NegativeInfinity, false, double.NaN);
        var nfGrid = Render(24, 14, 10, nonFiniteScene, 5);
        var hugeBar = WeatherDotSky.PlanRangeBar(-10, int.MaxValue, double.NegativeInfinity, double.PositiveInfinity, double.NaN, maxCells: 18);
        check("DotSky: non-finite celestial inputs and int.MaxValue range-bar span stay bounded without overflow",
            nfGrid.Length == 24 * 14
            && hugeBar.Count == 18 && hugeBar.LowIndex >= 0 && hugeBar.HighIndex >= hugeBar.LowIndex && hugeBar.HighIndex < hugeBar.Count && hugeBar.NowIndex is null);

        // CodeRabbit review regression checks: span overflow guard, hail+rain per frame, whitespace raw Condition fallback, and
        // sleet minute outlook / rain alert.
        WeatherDotSky.RenderScene(65536, 65536, 16, in pUnknown, 0, Span<WeatherDotLayer>.Empty);
        var gStormHailT0 = Render(46, 24, 18, pStormHail, 0);
        var gStormHailT1 = Render(46, 24, 18, pStormHail, 1);
        string blankFallback = WeatherText.Condition(new WeatherSnapshot { Current = new CurrentPart { Code = null, IsDay = true, Condition = "   " } });
        var sleetNow = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.FromHours(8));
        var sleetSnap = new WeatherSnapshot
        {
            Today = "2026-12-10",
            UtcOffsetMinutes = 480,
            Current = new CurrentPart { Code = 68, IsDay = true },
            Hours = [new HourPoint { Time = "2026-12-10T14:00", Code = 68 }],
            Minutes = [new MinutePoint { Time = "2026-12-10T14:00", Precip = 0 }, new MinutePoint { Time = "2026-12-10T14:05", Precip = 0.5, PrecipType = null }]
        };
        var sleetOutlook = WeatherSummary.Outlook(sleetSnap, sleetNow);
        string sleetAlert = sleetOutlook is not null ? WeatherSummary.RainAlert(sleetOutlook) : "";
        string sleetSentence = WeatherSummary.Sentence(sleetSnap, sleetNow, TemperatureUnit.Celsius);
        check("DotSky: 65536x65536 span overflow guard, hail+rain on adjacent ticks, blank raw Condition, and sleet minute outlook",
            gStormHailT0.Contains(WeatherDotLayer.Rain) && gStormHailT0.Contains(WeatherDotLayer.Snow)
            && gStormHailT1.Contains(WeatherDotLayer.Rain) && gStormHailT1.Contains(WeatherDotLayer.Snow)
            && !string.IsNullOrWhiteSpace(blankFallback)
            && sleetOutlook is { Sleet: true, Snow: false }
            && (sleetAlert.Contains("雨夹雪", StringComparison.Ordinal) || sleetAlert.Contains("Sleet", StringComparison.Ordinal))
            && (sleetSentence.Contains("雨夹雪", StringComparison.Ordinal) || sleetSentence.Contains("Sleet", StringComparison.Ordinal)));

        // A minute the source marks rain or snow, in an hour of sleet, is sleet; without hours, the current conditions' "mixed" is.
        WeatherSnapshot Minutes(string? minuteType, HourPoint[] hours, string? currentType) => new()
        {
            Today = "2026-12-10",
            UtcOffsetMinutes = 480,
            Current = new CurrentPart { Code = 68, IsDay = true, PrecipType = currentType },
            Hours = hours,
            Minutes = [new MinutePoint { Time = "2026-12-10T14:00", Precip = 0 }, new MinutePoint { Time = "2026-12-10T14:05", Precip = 0.5, PrecipType = minuteType }]
        };
        HourPoint[] sleetHour = [new HourPoint { Time = "2026-12-10T14:00", Code = 68 }];
        HourPoint[] snowHour = [new HourPoint { Time = "2026-12-10T14:00", Code = 73 }];
        check("Rain outlook: sleet from the hour's code over a minute's rain or snow, and from the current conditions' \"mixed\"",
            WeatherSummary.Outlook(Minutes("rain", sleetHour, null), sleetNow) is { Sleet: true, Snow: false }
            && WeatherSummary.Outlook(Minutes("snow", sleetHour, null), sleetNow) is { Sleet: true, Snow: false }
            && WeatherSummary.Outlook(Minutes(null, [], "mixed"), sleetNow) is { Sleet: true, Snow: false }
            && WeatherSummary.Outlook(Minutes("snow", snowHour, null), sleetNow) is { Sleet: false, Snow: true }
            && WeatherSummary.Outlook(Minutes("rain", snowHour, null), sleetNow) is { Sleet: false, Snow: false });

        // Xiaomi supplemental Open-Meteo budget: when prior fetch took >10s (e.g. 12s of 15s source budget),
        // supplement times out inside remaining budget with headroom for embedded fallback, while user cancellation propagates.
        var bFast = XiaomiSource.ComputeHourlyFallbackBudget(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(1));
        var bLate = XiaomiSource.ComputeHourlyFallbackBudget(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(12));
        var bExhausted = XiaomiSource.ComputeHourlyFallbackBudget(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(14));
        using var outerSourceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var timedOutSupplement = XiaomiSource.TrySupplementHourlyAsync(
            async ct => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return new WeatherPart(); },
            sourceTimeout: TimeSpan.FromSeconds(15),
            elapsed: TimeSpan.FromSeconds(13.2),
            token: outerSourceTimeout.Token).GetAwaiter().GetResult();
        bool userCancelPropagated = false;
        using (var userCts = new CancellationTokenSource())
        {
            userCts.Cancel();
            try
            {
                _ = XiaomiSource.TrySupplementHourlyAsync(
                    async ct => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return new WeatherPart(); },
                    sourceTimeout: TimeSpan.FromSeconds(15),
                    elapsed: TimeSpan.FromSeconds(1),
                    token: userCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { userCancelPropagated = true; }
        }
        check("Xiaomi: supplemental Open-Meteo respects remaining source budget (>10s prior fetch falls back cleanly; user cancel propagates)",
            bFast == TimeSpan.FromSeconds(5)
            && bLate > TimeSpan.Zero && bLate <= TimeSpan.FromSeconds(1.5)
            && bExhausted == TimeSpan.Zero
            && timedOutSupplement is null && !outerSourceTimeout.IsCancellationRequested
            && userCancelPropagated);
    }

    // A scene for a WMO code at a city hour: day between sunrise and sunset, as the page decides when it has both.
    private static WeatherSceneParams Scene(int code, double hour, double sunrise = 6, double sunset = 18, double moon = 0.5, double? wind = null, double? temp = null)
        => new(WeatherPhenomenon.Resolve(code, windKmh: wind, tempC: temp), hour, sunrise, sunset, hour >= sunrise && hour < sunset, moon);

    // One frame in a new grid.
    private static WeatherDotLayer[] Render(int cols, int rows, int horizon, WeatherSceneParams scene, int tick)
    {
        var grid = new WeatherDotLayer[cols * rows];
        WeatherDotSky.RenderScene(cols, rows, horizon, in scene, tick, grid);
        return grid;
    }
}
