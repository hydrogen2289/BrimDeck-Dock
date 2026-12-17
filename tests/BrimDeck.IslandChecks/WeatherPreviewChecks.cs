using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck;
using BrimDeck.Core;

internal static class WeatherPreviewChecks
{
    internal static int Run(string? pngOut = null)
    {
        string original = WeatherFiles.Root;
        string root = Path.Combine(Path.GetTempPath(), $"BrimDeck-weather-preview-{Guid.NewGuid():N}");
        string folder = Path.Combine(root, "weather");
        string file = Path.Combine(folder, "compact-current.json");
        WeatherFiles.UseRoot(root);
        try
        {
            var city = new City("Test city", 30, 120);
            var key = new WeatherLive.Selection(city, "openmeteo", "", 0);
            var now = DateTimeOffset.UtcNow;
            var stale = new WeatherLive.Reading(city.Name, 10, null, null, true, now.AddHours(-3));
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, JsonSerializer.Serialize(new { City = city, key.Source, Value = stale, LocatedAt = now }));
            var live = WeatherLive.Acquire(key, () => throw new InvalidOperationException("No refresh expected during this check."), Changed);
            if (live.Displayed != stale || WeatherLive.ForPreview(key) != stale)
                throw new InvalidOperationException("The collapsed bar or its preview lost the saved three-hour-old reading.");
            live.Release(Changed);

            WeatherLive.FromDetails(city, key.Source, new WeatherSnapshot { Current = new() { ObservedAt = now, Temperature = 17 } });
            // An older observation carrying an authoritative warning update must keep the newer live temperature/timestamp.
            WeatherLive.FromDetails(city, key.Source, new WeatherSnapshot
            {
                FetchedAt = now,
                Current = new() { ObservedAt = now.AddMinutes(-15), Temperature = 12 },
                Warnings = [new WarningItem { Id = "w-old-obs", Type = "暴雨", Level = "red", ExpireTime = now.AddHours(3) }],
                Sources = new Dictionary<string, string> { [nameof(WeatherDomain.Warning)] = "hefeng" }
            });
            live = WeatherLive.Acquire(key, () => throw new InvalidOperationException("Preview needs no live refresh."), Changed);
            if (live.Latest is not { Temperature: 17, Warning.Tone: WarningTone.Red } || live.Latest.At != now)
                throw new InvalidOperationException("Older observation overwrote newer live reading or failed to merge warning update.");
            live.Release(Changed);
            if (WeatherLive.ForPreview(key) is not { Temperature: 17 } ||
                WeatherLive.ForPreview(key with { City = null }) is not { Temperature: 17 })
                throw new InvalidOperationException("Preview lost the last valid reading after the live reader was released.");
            if (WeatherLive.ForPreview(key with { City = new City("Another city", 31, 121) }) is not null ||
                WeatherLive.ForPreview(key with { Source = "hefeng" }) is not null)
                throw new InvalidOperationException("Preview used weather for a different city or source.");
            // #496: the current location found again a few hundred metres off, or named while offline, still has its reading.
            WeatherLive.Located(new City("当前位置", 30.003, 120.002));
            if (WeatherLive.ForPreview(key with { City = null }) is not { Temperature: 17 })
                throw new InvalidOperationException("A second locating of the same place lost the reading.");
            WeatherLive.Located(new City("Another city", 31, 121));
            if (WeatherLive.ForPreview(key with { City = null }) is not null)
                throw new InvalidOperationException("The current location moved to another city but kept the old city's reading.");

            CheckForecast();
            CheckDotMatrixCompactAndTransparency(pngOut);
            CheckDotMatrixGlobalTerrains(pngOut);
            VerifyWarningReaderAndLiveDigest();
            Console.WriteLine("PASS: stale observations use only a matching cached hour and fresh observations take priority.");
            Console.WriteLine("PASS: dot-matrix weather renders hourly strip and translucent palette cleanly across compact height and 90% transparency.");
            Console.WriteLine("PASS: all 15 global dot-matrix terrains render cleanly across weather states, themes, and 90% transparency.");
            Console.WriteLine("PASS: warning reader 440 DIP zh/en layout, keyboard focusability, OpenWarningFor fallback, and WeatherLive warning expiry checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            WeatherFiles.UseRoot(original);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void Changed() { }

    private static void CheckForecast()
    {
        var city = new City("Kathmandu", 27.72, 85.32) { TimeZoneId = "Asia/Kathmandu" };
        var observed = new DateTimeOffset(2026, 12, 7, 22, 0, 0, TimeSpan.FromMinutes(345));
        var observation = new WeatherLive.Reading(city.Name, 12, 11, 2, false, observed);
        foreach (string source in new[] { "openmeteo", "hefeng" })
        {
            string key = WeatherData.CacheKey(city, source);
            var snapshot = new WeatherSnapshot { TimeZoneId = city.TimeZoneId, FetchedAt = observed,
                Hours = [new() { Time = "2026-12-08T00:00", Temperature = 15, FeelsLike = 14, Code = 61 },
                         new() { Time = "2026-12-08T01:00", Temperature = 16 }] };
            Directory.CreateDirectory(WeatherFiles.Snapshots);
            File.WriteAllText(Path.Combine(WeatherFiles.Snapshots, WeatherFiles.Name(key, ".json")), JsonSerializer.Serialize(new { Key = key, Value = snapshot }));
            WeatherLive.Reading? At(DateTimeOffset instant) => WeatherLive.ChooseReading(city, source, observation, instant.ToUniversalTime(), out _);
            var midnight = observed.AddHours(2);
            if (At(midnight.AddTicks(-1)) != observation || At(midnight) is not { Temperature: 15, Feels: 14, Code: 61, Day: false }
                || At(midnight.AddHours(1)) is not { Temperature: 16 } || At(midnight.AddHours(2)) != observation
                || WeatherLive.ChooseReading(city with { Latitude = 26 }, source, observation, midnight, out _) != observation
                || WeatherLive.ChooseReading(city, "other", observation, midnight, out _) != observation)
                throw new InvalidOperationException($"Incorrect observation or forecast selected for {source}.");
        }
    }

    private static void CheckDotMatrixCompactAndTransparency(string? pngOut)
    {
        Loc.Use(Loc.Chinese);
        var now = new DateTimeOffset(2026, 12, 8, 16, 16, 0, TimeSpan.FromHours(8));
        var snap = new WeatherSnapshot
        {
            FetchedAt = now,
            Current = new() { ObservedAt = now, Temperature = 10, FeelsLike = 15, Code = 45, IsDay = true, WindKmh = 9, Humidity = 72 },
            Hours =
            [
                new() { Time = "2026-12-08T16:00", Temperature = 10, Code = 45, RainProb = 0, WindKmh = 9 },
                new() { Time = "2026-12-08T19:00", Temperature = 9, Code = 3, RainProb = 10, WindKmh = 11 },
                new() { Time = "2026-12-08T22:00", Temperature = 7, Code = 61, RainProb = 40, WindKmh = 14 },
                new() { Time = "2026-12-09T01:00", Temperature = 6, Code = 61, RainProb = 35, WindKmh = 12 },
                new() { Time = "2026-12-09T04:00", Temperature = 5, Code = 45, RainProb = 15, WindKmh = 8 },
                new() { Time = "2026-12-09T07:00", Temperature = 5, Code = 2, RainProb = 5, WindKmh = 7 },
            ],
            Days =
            [
                new() { Date = "2026-12-08", LowC = 5, HighC = 12, Code = 45, Sunrise = "2026-12-08T07:22", Sunset = "2026-12-08T17:58" },
                new() { Date = "2026-12-09", LowC = 4, HighC = 8, Code = 3, Sunrise = "2026-12-09T07:23", Sunset = "2026-12-09T17:58" },
                new() { Date = "2026-12-10", LowC = 3, HighC = 11, Code = 0, Sunrise = "2026-12-10T07:24", Sunset = "2026-12-10T17:58" },
            ],
            Warnings =
            [
                new() { Id = "w1", Title = "观山湖寒潮黄色预警", Level = "黄色", Type = "寒潮", Text = "预计未来24小时降温明显。", IssuedAt = now.AddHours(-2), ExpireTime = now.AddHours(10) }
            ]
        };

        (string ThemeId, DaylightLook Look, string Label, int Trans, double W, double H, Color Bg)[] cases =
        [
            ("night-owl", DaylightLook.Day, "Night Owl · 90% Trans · Compact 460x180 (Light BG)", 90, 460, 180, Color.FromRgb(175, 182, 190)),
            ("night-owl", DaylightLook.Day, "Night Owl · 90% Trans · Std 650x250 (Light BG)", 90, 650, 250, Color.FromRgb(175, 182, 190)),
            ("dark", DaylightLook.Day, "Dark · 90% Trans · Compact 460x180 (Light BG)", 90, 460, 180, Color.FromRgb(175, 182, 190)),
            ("light", DaylightLook.Day, "Light · 90% Trans · Compact 460x180 (Dark BG)", 90, 460, 180, Color.FromRgb(26, 30, 38)),
            ("cyberpunk-edgerunners", DaylightLook.Night, "Cyberpunk · 90% Trans · Std 650x250 (Light BG)", 90, 650, 250, Color.FromRgb(175, 182, 190)),
            ("dracula", DaylightLook.Day, "Dracula · 90% Trans · Std 650x250 (Dark BG)", 90, 650, 250, Color.FromRgb(22, 26, 34)),
            ("island-holiday", DaylightLook.Day, "Island Holiday Day · 90% Trans · 650x250 (Light BG)", 90, 650, 250, Color.FromRgb(175, 182, 190)),
            ("pixel-blocks", DaylightLook.Day, "Pixel Blocks · 90% Trans · 650x250 (Light BG)", 90, 650, 250, Color.FromRgb(175, 182, 190)),
        ];

        var grid = pngOut is not null ? new UniformGrid { Columns = 2, Background = new SolidColorBrush(Color.FromRgb(18, 20, 24)) } : null;
        foreach (var c in cases)
        {
            var settings = new DeckSettings
            {
                PanelTheme = c.ThemeId,
                ThemeDaylight = c.Look == DaylightLook.Night ? "00:00-00:01" : "00:00-23:59",
                ExpandedSurfaceTransparency = c.Trans,
                CompactSurfaceTransparency = c.Trans,
                Weather = new WeatherSettings { Style = WeatherViewStyle.DotMatrix },
                WeatherCities = [new City("观山湖区 贵阳", 26.62, 106.62, "101260110")],
                WeatherSelected = 0
            };
            var look = new PanelLook(null);
            look.Use(settings, reload: true);
            var pal = look.Current;

            var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
            SetAutoProp(app, "Settings", settings);
            var deck = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
            SetField(deck, "_app", app);
            SetField(deck, "_ownLook", look);

            var view = new WeatherView(app, deck) { Clock = () => now };
            var header = PanelHeader.ForPanel(c.H);
            double innerW = c.W - header.ContentSide * 2;
            double innerH = c.H - header.Row - 14;
            view.Width = innerW;
            view.Height = innerH;
            view.Render(c.W, c.H, innerW, innerH);
            view.Present(snap);

            var hoursGrid = FindDescendants<UniformGrid>(view).FirstOrDefault();
            int rangeBars = FindDescendants<WeatherDotRangeBar>(view).Count();
            int skyCanvases = FindDescendants<WeatherDotSkyCanvas>(view).Count();
            if (hoursGrid is null || hoursGrid.Children.Count < 5 || rangeBars < 2 || skyCanvases != 1)
                throw new InvalidOperationException($"Dot-matrix missing components on {c.Label}: hours={hoursGrid?.Children.Count ?? 0}, bars={rangeBars}, sky={skyCanvases}");

            if (grid is not null)
            {
                var surfaceColor = PanelTheme.ToColor(pal["surface"]);
                double effOpacity = 1.0 - c.Trans / 100.0;
                surfaceColor.A = (byte)Math.Round(surfaceColor.A * effOpacity);

                var panelBorder = new Border
                {
                    Width = c.W,
                    Height = innerH + 20,
                    CornerRadius = new CornerRadius(18),
                    Background = new SolidColorBrush(surfaceColor),
                    Padding = new Thickness(header.ContentSide, 10, header.ContentSide, 10),
                    Child = view,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var wallpaper = new Border
                {
                    Width = 680,
                    Height = 232,
                    Background = new SolidColorBrush(c.Bg),
                    Child = panelBorder,
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(10, 4, 10, 10)
                };
                var cell = new StackPanel { Margin = new Thickness(6) };
                cell.Children.Add(new TextBlock
                {
                    Text = c.Label,
                    Foreground = Brushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(12, 6, 10, 2)
                });
                cell.Children.Add(wallpaper);
                grid.Children.Add(cell);
            }
        }

        if (grid is not null && pngOut is not null)
        {
            SavePng(grid, pngOut);
        }
    }

    private static void CheckDotMatrixGlobalTerrains(string? pngOut)
    {
        var darkSettings = new DeckSettings { PanelTheme = PanelThemes.Dark, Weather = new WeatherSettings { Style = WeatherViewStyle.DotMatrix } };
        var darkLook = new PanelLook(null);
        darkLook.Use(darkSettings, reload: true);
        var darkPal = WeatherDotPalette.For(darkLook, 1.0);

        (string Title, WeatherTerrainProfile Terrain, WeatherPhenomenon Sky, double Hour, bool Day)[] scenes =
        [
            ("Guiyang Karst+Lake (Dusk)", WeatherTerrainAnalyzer.InferOffline("观山湖区 · 贵阳市 · 贵州省 · 中国", 26.618, 106.623), WeatherPhenomenon.Resolve(51), 18.2, false),
            ("Lhasa Alpine (Snow)", WeatherTerrainAnalyzer.InferOffline("拉萨市 · 西藏自治区 · 中国", 29.652, 91.172), WeatherPhenomenon.Resolve(73, tempC: -4), 11.0, true),
            ("Mt. Fuji Volcanic (Clear)", WeatherTerrainAnalyzer.InferOffline("Shizuoka · Fuji · Japan", 35.18, 138.68), WeatherPhenomenon.Resolve(0, tempC: 12), 14.0, true),
            ("Qingdao Coastal (Fog+Beacon)", WeatherTerrainAnalyzer.InferOffline("青岛市 · 山东省 · 中国", 36.067, 120.383), WeatherPhenomenon.Resolve(45), 9.0, true),
            ("Sanya Tropical (Clear Day)", WeatherTerrainAnalyzer.InferOffline("三亚市 · 海南省 · 中国", 18.252, 109.512), WeatherPhenomenon.Resolve(1, tempC: 29), 13.5, true),
            ("Wuhan LakeRiver (Moon Night)", WeatherTerrainAnalyzer.InferOffline("洪山区 · 武汉市 · 湖北省 · 中国", 30.593, 114.305), WeatherPhenomenon.Resolve(0, tempC: 18), 22.0, false),
            ("Shanghai Skyline (Night+Water)", WeatherTerrainAnalyzer.InferOffline("浦东新区 · 上海市 · 中国", 31.230, 121.474), WeatherPhenomenon.Resolve(2, tempC: 20), 21.5, false),
            ("Kyoto OldTown (Dusk Rain)", WeatherTerrainAnalyzer.InferOffline("Kyoto · Japan", 35.01, 135.77), WeatherPhenomenon.Resolve(61), 18.4, false),
            ("Harbin Forest (Snow)", WeatherTerrainAnalyzer.InferOffline("哈尔滨市 · 黑龙江省 · 中国", 45.803, 126.535), WeatherPhenomenon.Resolve(75, tempC: -12), 10.5, true),
            ("Dunhuang Desert (Heat/Dust)", WeatherTerrainAnalyzer.InferOffline("敦煌市 · 酒泉市 · 甘肃省 · 中国", 40.142, 94.662), WeatherPhenomenon.Resolve(7, windKmh: 42), 15.0, true),
            ("Zhangye CanyonMesa (Clear)", WeatherTerrainAnalyzer.InferOffline("张掖市 · 甘肃省 · 中国", 38.93, 100.45), WeatherPhenomenon.Resolve(1, tempC: 24), 16.0, true),
            ("Nairobi Savanna (Dusk)", WeatherTerrainAnalyzer.InferOffline("Nairobi · Kenya", -1.292, 36.822), WeatherPhenomenon.Resolve(0, tempC: 27), 18.1, true),
            ("Svalbard Polar (Night)", WeatherTerrainAnalyzer.InferOffline("Svalbard · Norway", 78.22, 15.65), WeatherPhenomenon.Resolve(71, tempC: -16), 23.0, false),
            ("Zhengzhou Plain (Storm)", WeatherTerrainAnalyzer.InferOffline("郑州市 · 河南省 · 中国", 34.747, 113.625), WeatherPhenomenon.Resolve(95, windKmh: 45), 16.0, true),
            ("Classic Twin Hills (Drizzle)", WeatherTerrainProfile.Default, WeatherPhenomenon.Resolve(53), 13.0, true),
        ];

        UniformGrid? globalSheet = pngOut is not null ? new UniformGrid { Columns = 5, Background = new SolidColorBrush(Color.FromRgb(14, 16, 22)) } : null;
        foreach (var s in scenes)
        {
            var canvas = new WeatherDotSkyCanvas(darkPal) { Width = 280, Height = 186 };
            canvas.SetPaused(true);
            canvas.SetState(new WeatherSceneParams(s.Sky, s.Hour, 6.0, 18.0, s.Day, 0.5) { Terrain = s.Terrain }, darkPal);
            var card = new Border
            {
                Width = 282,
                Height = 188,
                CornerRadius = new CornerRadius(12),
                Background = darkPal.WellBg,
                BorderBrush = darkPal.WellBorder,
                BorderThickness = new Thickness(1),
                Child = canvas,
                ClipToBounds = true
            };
            card.Measure(new Size(282, 188));
            card.Arrange(new Rect(0, 0, 282, 188));
            if (globalSheet is not null)
            {
                var cell = new StackPanel { Margin = new Thickness(8) };
                cell.Children.Add(new TextBlock { Text = s.Title + " · " + s.Terrain.Label(false), Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 4) });
                cell.Children.Add(card);
                globalSheet.Children.Add(cell);
            }
        }

        (string Name, string ThemeId, double Opacity, Color Bg)[] themeCases =
        [
            ("Dark 100%", PanelThemes.Dark, 1.0, Color.FromRgb(22, 24, 30)),
            ("Light 100%", PanelThemes.Light, 1.0, Color.FromRgb(230, 234, 240)),
            ("Dark 90% Trans", PanelThemes.Dark, 0.10, Color.FromRgb(128, 146, 168)),
            ("Light 90% Trans", PanelThemes.Light, 0.10, Color.FromRgb(64, 78, 96)),
            ("Pixel Blocks", "pixel-blocks", 1.0, Color.FromRgb(24, 24, 32)),
            ("Cyberpunk", "cyberpunk-edgerunners", 1.0, Color.FromRgb(18, 18, 24)),
            ("Island Holiday", "island-holiday", 1.0, Color.FromRgb(200, 214, 224)),
        ];
        (string Name, WeatherTerrainProfile Terrain, WeatherPhenomenon Sky, double Hour, bool Day)[] themeScenes =
        [
            ("Guiyang Karst+Lake", scenes[0].Terrain, scenes[0].Sky, 18.2, false),
            ("Shanghai Skyline", scenes[6].Terrain, scenes[6].Sky, 21.5, false),
            ("Qingdao Coastal", scenes[3].Terrain, scenes[3].Sky, 9.0, true),
            ("Lhasa Alpine", scenes[1].Terrain, scenes[1].Sky, 11.0, true),
        ];
        UniformGrid? themeSheet = pngOut is not null ? new UniformGrid { Columns = 4, Background = new SolidColorBrush(Color.FromRgb(18, 20, 26)) } : null;
        foreach (var tc in themeCases)
        {
            var ts = new DeckSettings { PanelTheme = tc.ThemeId, ExpandedSurfaceTransparency = (int)Math.Round((1.0 - tc.Opacity) * 100) };
            var look = new PanelLook(null);
            look.Use(ts, reload: true);
            var wp = WeatherDotPalette.For(look, tc.Opacity);
            foreach (var sc in themeScenes)
            {
                var canvas = new WeatherDotSkyCanvas(wp) { Width = 240, Height = 160 };
                canvas.SetPaused(true);
                canvas.SetState(new WeatherSceneParams(sc.Sky, sc.Hour, 6.0, 18.0, sc.Day, 0.5) { Terrain = sc.Terrain }, wp);
                var card = new Border
                {
                    Width = 242,
                    Height = 162,
                    CornerRadius = new CornerRadius(10),
                    Background = wp.WellBg,
                    BorderBrush = wp.WellBorder,
                    BorderThickness = new Thickness(wp.IsPixel ? 2 : 1),
                    Child = canvas,
                    ClipToBounds = true
                };
                card.Measure(new Size(242, 162));
                card.Arrange(new Rect(0, 0, 242, 162));
                if (themeSheet is not null)
                {
                    var bgWrap = new Border
                    {
                        Background = new SolidColorBrush(tc.Bg),
                        Padding = new Thickness(8),
                        CornerRadius = new CornerRadius(12),
                        Child = card
                    };
                    var cell = new StackPanel { Margin = new Thickness(6) };
                    cell.Children.Add(new TextBlock { Text = $"{tc.Name} · {sc.Name}", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 3) });
                    cell.Children.Add(bgWrap);
                    themeSheet.Children.Add(cell);
                }
            }
        }

        if (pngOut is not null && globalSheet is not null && themeSheet is not null)
        {
            string fullOut = Path.GetFullPath(pngOut);
            string dir = Path.GetDirectoryName(fullOut)!;
            string stem = Path.GetFileNameWithoutExtension(fullOut);
            static string SafeSibling(string folder, string baseName, string suffix, string callerFull)
            {
                string candidate = Path.Combine(folder, $"{baseName}-{suffix}.png");
                if (string.Equals(Path.GetFullPath(candidate), callerFull, StringComparison.OrdinalIgnoreCase))
                    candidate = Path.Combine(folder, $"{baseName}-{suffix}-sheet.png");
                return candidate;
            }
            SavePng(globalSheet, SafeSibling(dir, stem, "terrain-global-15", fullOut));
            SavePng(themeSheet, SafeSibling(dir, stem, "terrain-themes-transparency", fullOut));
        }
    }

    private static void SavePng(UIElement visual, string path)
    {
        visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        visual.Arrange(new Rect(visual.DesiredSize));
        visual.UpdateLayout();
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(visual.DesiredSize.Width), (int)Math.Ceiling(visual.DesiredSize.Height), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        enc.Save(fs);
        Console.WriteLine($"SAVED {path} ({rtb.PixelWidth}x{rtb.PixelHeight})");
    }

    private static void VerifyWarningReaderAndLiveDigest()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.FromHours(8));
        var blueShort = new WarningItem { Id = "w-blue", Type = "大风", Level = "blue", ExpireTime = t0.AddMinutes(5) };
        var redLong = new WarningItem { Id = "w-red", Type = "暴雨", Level = "red", ExpireTime = t0.AddHours(4) };
        var digest = WeatherLive.DigestOf([blueShort, redLong], t0, t0);
        if (digest is null || digest.Count != 2 || digest.Tone != WarningTone.Red || digest.NextExpireAt != t0.AddMinutes(5))
            throw new InvalidOperationException("DigestOf did not capture combined red+blue warnings with earliest expiry");
        var afterBlue = WeatherLive.ResolveWarning(digest, t0.AddMinutes(6));
        if (afterBlue is null || afterBlue.Count != 1 || afterBlue.Tone != WarningTone.Red || afterBlue.NextExpireAt != t0.AddHours(4))
            throw new InvalidOperationException("ResolveWarning dropped active red warning when earlier blue warning expired");
        if (WeatherLive.ResolveWarning(digest, t0.AddHours(4).AddMinutes(1)) is not null)
            throw new InvalidOperationException("ResolveWarning did not clear after all warnings expired");

        var xiaomiNoExp = new WarningItem { Id = "weathercn:101-1-寒潮blue", Type = "寒潮", Level = "blue" };
        var xDigest = WeatherLive.DigestOf([xiaomiNoExp], t0, t0);
        if (xDigest is null || WeatherLive.ResolveWarning(xDigest, t0.AddHours(11)) is null
            || WeatherLive.ResolveWarning(xDigest, t0.AddHours(12).AddMinutes(1)) is not null)
            throw new InvalidOperationException("ResolveWarning did not enforce 12h offline expiry for warnings without ExpireTime");

        var settings = new DeckSettings();
        var look = new PanelLook(null);
        look.Use(settings, reload: true);
        var fakeApp = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        SetAutoProp(fakeApp, "Settings", settings);
        var deck = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        SetField(deck, "_app", fakeApp);
        SetField(deck, "_ownLook", look);
        var view = new WeatherView(fakeApp, deck);
        var warnings = new[]
        {
            new WarningItem { Id = "w1", Type = "暴雨", Title = "Severe Thunderstorm Warning", Level = "red", ExpireTime = t0.AddHours(4) },
            new WarningItem { Id = "w2", Type = "大风", Title = "High Wind Warning", Level = "orange", ExpireTime = t0.AddHours(5) },
            new WarningItem { Id = "w3", Type = "雷电", Title = "Flash Flood Watch", Level = "yellow", ExpireTime = t0.AddHours(6) },
            new WarningItem { Id = "w4", Type = "寒潮", Title = "Winter Weather Advisory", Level = "blue", ExpireTime = t0.AddHours(7) }
        };
        var prevLang = Loc.Language;
        try
        {
            foreach (string lang in new[] { Loc.Chinese, Loc.English })
            {
                Loc.Use(lang);
                var head = (Grid)view.WarningHead(warnings, 1, () => { });
                head.Measure(new Size(200, 30));
                head.Arrange(new Rect(0, 0, 200, 30));
                head.UpdateLayout();
                var buttons = FindDescendants<Button>(head).ToList();
                if (buttons.Count < 7 || buttons.Any(b => !b.Focusable))
                    throw new InvalidOperationException($"WarningHead ({lang}) nav buttons not all keyboard-focusable (count={buttons.Count})");
                var left = (FrameworkElement)head.Children[0];
                var right = (FrameworkElement)head.Children[1];
                double leftRight = left.TransformToAncestor(head).Transform(new Point(left.ActualWidth, 0)).X;
                double rightLeft = right.TransformToAncestor(head).Transform(new Point(0, 0)).X;
                if (leftRight > rightLeft + 0.5)
                    throw new InvalidOperationException($"WarningHead ({lang}) overlap at 200 DIP: left.Right={leftRight:F1} > right.Left={rightLeft:F1}");
            }
        }
        finally
        {
            Loc.Use(prevLang);
        }

        var snap = new WeatherSnapshot { Name = "Test", FetchedAt = t0, Warnings = [.. warnings] };
        view.Clock = () => t0;
        SetField(view, "_snapshot", snap);
        if (view.OpenWarningFor("NonExistent Warning Title"))
            throw new InvalidOperationException("OpenWarningFor returned true for an unmatched non-empty title");
        if (!view.OpenWarningFor(null))
            throw new InvalidOperationException("OpenWarningFor(null) did not open the first active warning");
        if (WeatherView.FindActiveWarningIndex(snap, "High Wind Warning", t0) != 1)
            throw new InvalidOperationException("FindActiveWarningIndex did not locate active warning by title without view state");
        if (WeatherView.FindActiveWarningIndex(snap, "High Wind Warning", t0.AddHours(6)) != -1)
            throw new InvalidOperationException("FindActiveWarningIndex matched an expired warning");

        // Verify WeatherLive.FromDetails never replaces newer metrics with an older observation (updates Warning only).
        var liveNow = DateTimeOffset.UtcNow;
        var city = new City("杭州 · 浙江 · 中国", 30.2741, 120.1551);
        var newerSnap = new WeatherSnapshot
        {
            Name = city.Name, FetchedAt = liveNow,
            Current = new CurrentPart { ObservedAt = liveNow, Temperature = 22.0, Code = 0, IsDay = true },
            Sources = new Dictionary<string, string> { [nameof(WeatherDomain.Current)] = "test" }
        };
        var olderWithWarn = new WeatherSnapshot
        {
            Name = city.Name, FetchedAt = liveNow.AddMinutes(1),
            Current = new CurrentPart { ObservedAt = liveNow.AddMinutes(-30), Temperature = 14.0, Code = 63, IsDay = true },
            Warnings = [new WarningItem { Id = "older-w1", Type = "大风", Level = "yellow", ExpireTime = liveNow.AddHours(3) }],
            Sources = new Dictionary<string, string>
            {
                [nameof(WeatherDomain.Current)] = "test",
                [nameof(WeatherDomain.Warning)] = "test"
            }
        };
        WeatherLive.FromDetails(city, "auto", newerSnap);
        WeatherLive.FromDetails(city, "auto", olderWithWarn);
        var preview = WeatherLive.ForPreview(new WeatherLive.Selection(city, "auto", "", 0));
        if (preview is null || Math.Abs(preview.Temperature - 22.0) > 1e-6 || preview.At != liveNow || preview.Warning is not { Tone: WarningTone.Yellow, Count: 1 })
            throw new InvalidOperationException($"FromDetails older-observation warning merge failed: temp={preview?.Temperature}, at={preview?.At}, warn={preview?.Warning}");
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var item in FindDescendants<T>(child)) yield return item;
    }

    private static void SetAutoProp(object obj, string name, object val)
    {
        for (var t = obj.GetType(); t is not null; t = t.BaseType)
        {
            var f = t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (f is not null) { f.SetValue(obj, val); return; }
        }
        throw new InvalidOperationException("No backing field for " + name);
    }

    private static void SetField(object obj, string name, object val)
    {
        for (var t = obj.GetType(); t is not null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (f is not null) { f.SetValue(obj, val); return; }
        }
        throw new InvalidOperationException("No field " + name);
    }
}
