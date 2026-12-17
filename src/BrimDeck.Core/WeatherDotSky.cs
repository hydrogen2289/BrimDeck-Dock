using System.Globalization;

namespace BrimDeck.Core;

// Dot-matrix sky simulation and 7x7 pixel weather glyphs.
// Ported from jiuyang5354/bilibili-margin (src/content/ui/dotsky.ts, MIT License, Copyright (c) 2026 jiuyang5354),
// which itself adapts 21st "Weather Widget" by vijayksingh (MIT License); see ThirdPartyNotices.txt.
public enum WeatherDotLayer : byte
{
    Off = 0,
    Glow,
    Star,
    MoonDark,
    Moon,
    Sun,
    Ray,
    Heat,
    Bird,
    Snow,
    Rain,
    Bolt,
    Cloud,
    CloudDark,
    Fog,
    Wind,
    Hill,
    Horizon,
    Dust,
    Water,
    AccentLit
}

// Time is the hour's start in the city's time; null for the "now" slot.
public readonly record struct WeatherDotHourSlot(
    string Label,
    DateTime? Time,
    WeatherPhenomenon Phenomenon,
    double? Temp,
    int? RainProb,
    double? WindKmh,
    int? Code);

public readonly record struct WeatherDotDayRow(
    string Date,
    string Label,
    WeatherPhenomenon Phenomenon,
    double Low,
    double High,
    bool IsToday,
    int? Code,
    int? RainProb,
    double? WindMaxKmh);

public readonly record struct WeatherDotDailyPlan(
    WeatherDotDayRow[] Rows,
    int ScaleLow,
    int ScaleHigh,
    int Span);

public readonly record struct WeatherDotRangeCells(
    int Count,
    int LowIndex,
    int HighIndex,
    int? NowIndex);

public static class WeatherDotSky
{
    public const int FrameMs = 166;
    private static readonly DateTimeOffset FullMoonEpoch = new(2026, 9, 26, 16, 49, 0, TimeSpan.Zero);
    private const double SynodicDays = 29.530589;

    // Avoid duplicating the island's own clock: show city local time only when the city is in another time zone.
    public static bool ShouldShowCityClock(DateTimeOffset cityNow, TimeSpan systemOffset)
        => cityNow.Offset != systemOffset;

    // Moon age in [0, 1): 0 = new moon, 0.5 = full moon.
    public static double MoonAge(DateTimeOffset utcNow)
    {
        double days = (utcNow - FullMoonEpoch).TotalDays;
        double age = (days / SynodicDays + 0.5) % 1.0;
        return age < 0 ? age + 1.0 : age;
    }

    // Spherical curved terminator: half-chord shrinks near top/bottom poles so crescent/gibbous moons curve naturally.
    private static bool MoonLit(double dx, double dy, double radius, double age)
    {
        double halfChord = Math.Sqrt(Math.Max(0.04, radius * radius - dy * dy));
        double lit = (1.0 - Math.Cos(age * 2.0 * Math.PI)) / 2.0;
        double nx = dx / halfChord;
        return age < 0.5 ? nx >= 1.0 - 2.0 * lit : nx <= -(1.0 - 2.0 * lit);
    }

    // Deterministic parametric cloud slots (zero per-frame heap allocation; active count scales with CloudCover).
    private static readonly (double X, double Y, int Size, bool DarkBias)[] CloudAnchors =
    [
        (0.20, 0.22, 4, false),
        (0.66, 0.34, 5, true),
        (0.42, 0.18, 5, true),
        (0.86, 0.22, 4, false),
        (0.10, 0.36, 4, true),
        (0.56, 0.46, 3, false),
    ];

    // Zero-allocation parametric multi-layer renderer writing directly into a caller-owned cols * rows span.
    public static void RenderScene(
        int cols,
        int rows,
        int horizon,
        in WeatherSceneParams scene,
        int tick,
        Span<WeatherDotLayer> grid)
    {
        cols = Math.Max(10, cols);
        rows = Math.Max(8, rows);
        int hz = Math.Clamp(horizon, 4, rows - 1);
        long required = (long)cols * rows;
        if (grid.Length < required) return;
        int total = (int)required;
        grid[..total].Clear();

        var sky = scene.Sky;
        bool big = cols > 30;
        double h = WrapDouble(scene.LocalHour, 24);
        double sunrise = scene.Sunrise, sunset = scene.Sunset;
        if (!(sunrise >= 0 && sunset <= 24 && sunrise < sunset)) (sunrise, sunset) = (6, 18);
        bool isDay = scene.IsDay;
        double td = Math.Clamp((h - sunrise) / (sunset - sunrise), 0, 1);
        double tn = Math.Clamp(WrapDouble(h - sunset, 24) / (24.0 - (sunset - sunrise)), 0, 1);
        int dir = sky.WindSign >= 0 ? 1 : -1;

        static void PutCell(Span<WeatherDotLayer> g, int c, int hzLimit, double fx, double fy, WeatherDotLayer layer)
        {
            int x = (int)Math.Round(fx, MidpointRounding.AwayFromZero);
            int y = (int)Math.Round(fy, MidpointRounding.AwayFromZero);
            if ((uint)x >= (uint)c || (uint)y >= (uint)hzLimit) return;
            g[y * c + x] = layer;
        }

        // Unknown weather: render honest calm local terrain silhouette only (no fake clouds, precipitation, or celestial assumptions).
        if (sky.IsUnknown)
        {
            DrawGround(grid, cols, hz, scene.Terrain, snowy: false, cold: false, isDay: isDay, twilight: false, fogDensity: 0, windLevel: 0, reflectionCol: -1, moonReflection: false, tick: tick);
            return;
        }

        (double X, double Y) Arc(double t) => (
            3.0 + t * (cols - 7),
            hz - 1 - Math.Sin(Math.PI * t) * (hz - (big ? 8 : 6)));

        bool heavyCover = sky.CloudCover >= 0.80 || sky.HasThunder || sky.ObscurationDensity >= 0.80
            || (sky.HasPrecipitation && !sky.IsShower);
        bool twilight = (h >= sunrise - 0.75 && h <= sunrise + 0.55)
            || (h >= sunset - 0.55 && h <= sunset + 0.75);

        // 1. Civil twilight horizon glow (dawn & dusk when sky is not heavily overcast).
        if (twilight && !heavyCover)
        {
            for (int y = hz - 4; y < hz; y++)
                for (int x = 0; x < cols; x++)
                    if (((x + y) & 1) == 0 && (y >= hz - 2 || x % 4 == 0))
                        PutCell(grid, cols, hz, x, y, WeatherDotLayer.Glow);
        }

        // 2. Twinkling stars at night (density fades continuously with cloud cover and obscuration).
        if (!isDay && !heavyCover && sky.ObscurationDensity < 0.70)
        {
            double clearFactor = Math.Clamp((1.0 - sky.CloudCover) * (1.0 - sky.ObscurationDensity), 0.15, 1.0);
            int starCount = Math.Max(2, (int)Math.Round((big ? 16 : 7) * clearFactor, MidpointRounding.AwayFromZero));
            for (int s = 0; s < starCount; s++)
            {
                if (WrapInt(tick + s * 3, 9) != 0)
                    PutCell(grid, cols, hz, WrapInt(s * 17 + 5, cols), WrapInt(s * 7 + 1, Math.Max(1, hz - 4)), WeatherDotLayer.Star);
            }
        }

        // 3. Celestial bodies: Sun strictly when isDay, curved phased Moon strictly when !isDay.
        bool moonLit = false;
        if (!heavyCover)
        {
            if (isDay)
            {
                double r = big ? 3.5 : 2.6;
                var (px, py) = Arc(td);
                int sx = (int)Math.Round(px, MidpointRounding.AwayFromZero);
                int sy = (int)Math.Round(py, MidpointRounding.AwayFromZero);
                for (int dx = -4; dx <= 4; dx++)
                    for (int dy = -4; dy <= 4; dy++)
                        if (dx * dx + dy * dy <= r * r + 0.3)
                            PutCell(grid, cols, hz, sx + dx, sy + dy, WeatherDotLayer.Sun);

                if (sky.CloudCover < 0.70 && sky.ObscurationDensity < 0.65)
                {
                    ReadOnlySpan<(double dx, double dy)> dirs = WrapInt(tick, 4) < 2
                        ? [(0, -1), (0, 1), (-1, 0), (1, 0)]
                        : [(-0.72, -0.72), (0.72, -0.72), (-0.72, 0.72), (0.72, 0.72)];
                    foreach (var (ddx, ddy) in dirs)
                        for (double k = r + 1.6; k <= r + 2.8; k += 1.0)
                            PutCell(grid, cols, hz, sx + ddx * k, sy + ddy * k, WeatherDotLayer.Ray);
                }

                // Birds only on calm, mild, clear daytime skies (never in cold, precip, obscuration, or high wind).
                if (sky.CloudCover <= 0.18 && !sky.HasPrecipitation && sky.Obscuration == WeatherObscuration.None
                    && sky.Thermal != WeatherThermalState.Cold && sky.WindLevel < 0.55)
                {
                    int birdLimit = big ? 2 : 1;
                    for (int b = 0; b < birdLimit; b++)
                    {
                        int bx = WrapInt((int)Math.Floor(cols * 0.55) + b * 7 + dir * (tick / 2), cols + 4) - 2;
                        int by = (big ? 6 : 4) + b * 3;
                        int up = WrapInt(tick, 2) == 0 ? 1 : 0;
                        PutCell(grid, cols, hz, bx - 1, by - up, WeatherDotLayer.Bird);
                        PutCell(grid, cols, hz, bx, by, WeatherDotLayer.Bird);
                        PutCell(grid, cols, hz, bx + 1, by - up, WeatherDotLayer.Bird);
                    }
                }
            }
            else
            {
                double r = big ? 3.2 : 2.3;
                double age = double.IsFinite(scene.MoonPhase) ? Math.Clamp(scene.MoonPhase, 0, 1) : 0.5;
                var (qx, qy) = Arc(tn);
                int mx = (int)Math.Round(qx, MidpointRounding.AwayFromZero);
                int my = (int)Math.Round(qy, MidpointRounding.AwayFromZero);
                for (int dx = -4; dx <= 4; dx++)
                    for (int dy = -4; dy <= 4; dy++)
                    {
                        if (dx * dx + dy * dy > r * r + 0.4) continue;
                        bool lit = MoonLit(dx, dy, r, age);
                        if (lit) moonLit = true;
                        PutCell(grid, cols, hz, mx + dx, my + dy, lit ? WeatherDotLayer.Moon : WeatherDotLayer.MoonDark);
                    }
            }
        }

        // 4. Daytime-only heat shimmer (strictly suppressed at night, during precipitation, or heavy cloud/obscuration).
        if (sky.Thermal == WeatherThermalState.Hot && isDay && !sky.HasPrecipitation
            && sky.CloudCover < 0.65 && sky.Obscuration == WeatherObscuration.None)
        {
            const int stepX = 4;
            const int band = 6;
            for (int x = 1; x < cols; x += stepX)
                for (int y = hz - band; y < hz; y++)
                    if (WrapInt(y + tick, 3) == 0)
                        PutCell(grid, cols, hz, x + WrapInt(y + tick, 2), y, WeatherDotLayer.Heat);
        }

        // 5. Parametric cloud deck (0..6 stack-allocated clouds driven by CloudCover, CloudDark & WindLevel).
        int cloudCount = sky.CloudCover switch
        {
            < 0.12 => 0,
            < 0.34 => 1,
            < 0.64 => 2,
            < 0.82 => 3,
            < 0.96 => 4,
            _ => big ? 5 : 4
        };
        if (sky.HasPrecipitation && cloudCount < 2) cloudCount = 2;
        if (sky.HasThunder && cloudCount < 3) cloudCount = 3;

        Span<(int cx, int cy, int w, WeatherDotLayer layer)> clouds = stackalloc (int, int, int, WeatherDotLayer)[cloudCount];
        double drift = dir * tick * (0.20 + sky.WindLevel * 0.75);
        for (int i = 0; i < cloudCount; i++)
        {
            var anchor = CloudAnchors[i];
            int size = anchor.Size + (sky.HasThunder ? 1 : 0);
            int w = Math.Max(2, (int)Math.Round(size * (0.55 + (0.45 * cols) / 46.0), MidpointRounding.AwayFromZero));
            int cx = WrapInt((int)Math.Round(anchor.X * cols + drift, MidpointRounding.AwayFromZero), cols + 2 * w + 4) - w - 2;
            int cy = (int)Math.Round(anchor.Y * hz, MidpointRounding.AwayFromZero);
            bool dark = sky.CloudDark || (sky.CloudCover >= 0.85 && anchor.DarkBias);
            clouds[i] = (cx, cy, w, dark ? WeatherDotLayer.CloudDark : WeatherDotLayer.Cloud);
        }

        // 6. Precipitation layer (continuous intensity & wind-slanted physics across Rain, FreezingRain, Sleet, Snow, Hail).
        if (sky.HasPrecipitation)
        {
            double intensity = sky.PrecipIntensity;
            int slant = sky.WindLevel > 0.72 ? 2 : (sky.WindLevel > 0.32 || intensity > 0.72 ? 1 : 0);

            if (sky.PrecipKind is WeatherPrecipKind.Snow or WeatherPrecipKind.Sleet)
            {
                double snowShare = sky.PrecipKind == WeatherPrecipKind.Sleet ? intensity * 0.55 : intensity;
                int flakes = Math.Max(4, (int)Math.Round(snowShare * (big ? 48 : 18), MidpointRounding.AwayFromZero));
                bool blizzard = sky.PrecipKind == WeatherPrecipKind.Snow && intensity >= 0.90 && sky.WindLevel >= 0.75;
                int fallDiv = blizzard ? 1 : 2;
                for (int f = 0; f < flakes; f++)
                {
                    int sway = (int)Math.Round(Math.Sin(tick / 3.0 + f), MidpointRounding.AwayFromZero)
                        + dir * (int)Math.Round((sky.WindLevel * (blizzard ? 4.0 : 3.0) * (tick / 2.0)) / 2.0, MidpointRounding.AwayFromZero);
                    PutCell(grid, cols, hz, WrapInt(f * 13 + sway, cols), WrapInt(f * 7 + tick / fallDiv, hz), WeatherDotLayer.Snow);
                }
            }

            if (sky.PrecipKind is WeatherPrecipKind.Rain or WeatherPrecipKind.FreezingRain or WeatherPrecipKind.Sleet or WeatherPrecipKind.Hail)
            {
                double rainShare = sky.PrecipKind == WeatherPrecipKind.Sleet ? intensity * 0.65 : intensity;
                int step = rainShare > 0.72 ? 1 : (rainShare < 0.30 && !sky.IsShower ? 3 : 2);
                int fast = rainShare > 0.70 || sky.PrecipKind == WeatherPrecipKind.Hail ? 2 : 1;
                int gap = rainShare < 0.35 ? 6 : (rainShare > 0.75 ? 3 : 4);

                for (int i = 0; i < clouds.Length; i++)
                {
                    var (cx, cy, w, _) = clouds[i];
                    for (int x = cx - w + 1; x <= cx + w - 1; x++)
                    {
                        if (WrapInt(x, step) != 0) continue;
                        for (int y = cy + 2; y < hz; y++)
                        {
                            // Use coprime column phase (x * 5 + (x & 1)) so gap = 3/4/6 never aligns into solid horizontal bars.
                            if (WrapInt(y - tick * fast + x * 5 + (x & 1), gap) != 0) continue;
                            int dx = slant > 0 ? -dir * WrapInt(y, slant + 1) : 0;
                            // Freezing rain glints icy near ground; hail embeds dense falling hailstone pellets.
                            WeatherDotLayer dropLayer = WeatherDotLayer.Rain;
                            if (sky.PrecipKind == WeatherPrecipKind.FreezingRain && y >= hz - 4 && WrapInt(x + y, 3) == 0)
                                dropLayer = WeatherDotLayer.Snow;
                            else if (sky.PrecipKind == WeatherPrecipKind.Hail && WrapInt(x * 7 + y * 3 + tick, 3) == 0)
                                dropLayer = WeatherDotLayer.Snow;
                            PutCell(grid, cols, hz, x + dx, y, dropLayer);
                        }
                    }
                }
            }
        }

        // 7. Lightning bolt (tick == 0 guaranteed visible for deterministic single-frame captures; severe storms flash more & fork).
        int boltCycle = sky.SevereThunder ? 12 : 18;
        if (sky.HasThunder && clouds.Length > 0 && WrapInt(tick, boltCycle) < 3 && WrapInt(tick, boltCycle) != 1)
        {
            var c0 = clouds.Length > 1 ? clouds[1] : clouds[0];
            int lx = c0.cx;
            for (int y = c0.cy + 2, step = 0; y < hz; y++, step++)
            {
                lx += WrapInt(step, 6) < 3 ? -1 : 1;
                PutCell(grid, cols, hz, lx, y, WeatherDotLayer.Bolt);
                PutCell(grid, cols, hz, lx + 1, y, WeatherDotLayer.Bolt);
                if (sky.SevereThunder && step is >= 3 and <= 7)
                    PutCell(grid, cols, hz, lx + (step - 2), y, WeatherDotLayer.Bolt);
            }
        }

        // 8. Cloud silhouettes drawn over rain and celestial bodies.
        for (int i = 0; i < clouds.Length; i++)
        {
            var (cx, cy, w, layer) = clouds[i];
            for (int x = cx - w + 1; x <= cx + w - 1; x++) PutCell(grid, cols, hz, x, cy + 1, layer);
            for (int x = cx - w; x <= cx + w; x++) PutCell(grid, cols, hz, x, cy, layer);
            for (int x = cx - w + 1; x <= cx + w - 2; x++) PutCell(grid, cols, hz, x, cy - 1, layer);
            for (int x = cx - 1; x <= cx + 2; x++) PutCell(grid, cols, hz, x, cy - 2, layer);
            PutCell(grid, cols, hz, cx - w + 2, cy - 2, layer);
            PutCell(grid, cols, hz, cx - w + 3, cy - 2, layer);
            PutCell(grid, cols, hz, cx, cy - 3, layer);
            PutCell(grid, cols, hz, cx + 1, cy - 3, layer);
        }

        // 9. Atmospheric obscuration (Fog, RimeFog, Haze, Dust/Sandstorm).
        if (sky.Obscuration != WeatherObscuration.None && sky.ObscurationDensity > 0)
        {
            double density = sky.ObscurationDensity;
            if (sky.Obscuration == WeatherObscuration.Dust)
            {
                // Ochre dust bands + airborne drifting particles across the sky.
                ReadOnlySpan<int> dustBands = big ? [2, 5, 8, 11, 14] : [2, 4, 7, 10];
                int bandCount = Math.Clamp((int)Math.Round(density * dustBands.Length, MidpointRounding.AwayFromZero), 1, dustBands.Length);
                int dustSpeed = Math.Max(1, (int)Math.Round(1 + sky.WindLevel * 2));
                for (int i = 0; i < bandCount; i++)
                {
                    int y = hz - dustBands[i];
                    if (y < 1) continue;
                    int fillThreshold = density >= 0.80 ? 6 : 4;
                    for (int x = 0; x < cols; x++)
                        if (WrapInt(x - dir * tick * dustSpeed + i * 5, 9) < fillThreshold)
                            PutCell(grid, cols, hz, x, y, WeatherDotLayer.Dust);
                }
                int grains = Math.Max(6, (int)Math.Round(density * (big ? 28 : 12)));
                for (int g = 0; g < grains; g++)
                    PutCell(grid, cols, hz, WrapInt(g * 11 + dir * tick * dustSpeed, cols), WrapInt(g * 5 + 2, Math.Max(2, hz - 1)), WeatherDotLayer.Dust);
            }
            else
            {
                ReadOnlySpan<int> bands = big ? [2, 5, 8, 11] : [2, 4, 7];
                int count = Math.Clamp((int)Math.Round(density * bands.Length, MidpointRounding.AwayFromZero), 1, bands.Length);
                int fillThreshold = density >= 0.85 ? 7 : 5;
                for (int i = 0; i < count; i++)
                {
                    int way = (i & 1) == 1 ? -1 : 1;
                    int y = hz - bands[i];
                    for (int x = 0; x < cols; x++)
                    {
                        if (WrapInt(x + way * (tick / 2) + i * 3, 9) >= fillThreshold) continue;
                        WeatherDotLayer veil = sky.Obscuration switch
                        {
                            WeatherObscuration.RimeFog when WrapInt(x + i * 2 + tick / 3, 5) == 0 => WeatherDotLayer.Snow,
                            WeatherObscuration.Haze when i == 0 && WrapInt(x + tick / 4, 4) == 0 => WeatherDotLayer.Glow,
                            _ => WeatherDotLayer.Fog
                        };
                        PutCell(grid, cols, hz, x, y, veil);
                    }
                }
            }
        }

        // 10. Wind field streaks (composable across clear, storm, blizzard, sandstorm, squalls).
        if (sky.WindLevel >= 0.35)
        {
            int gusts = Math.Max(2, (int)Math.Round(sky.WindLevel * (big ? 9 : 4), MidpointRounding.AwayFromZero));
            int spanY = Math.Max(1, hz - 4);
            for (int g = 0; g < gusts; g++)
            {
                int wy = 2 + WrapInt(g * 5, spanY);
                int len = 3 + (g % 3);
                int raw = WrapInt(g * 17 + tick * 2, cols + 8) - 4;
                int wx = dir > 0 ? raw : cols - raw - len;
                for (int k = 0; k < len; k++) PutCell(grid, cols, hz, wx + k, wy, WeatherDotLayer.Wind);
                PutCell(grid, cols, hz, dir > 0 ? wx + len : wx - 1, wy - 1, WeatherDotLayer.Wind);
            }
        }

        // 11. Ground context: location-aware minimalist terrain silhouette resting on the horizon line,
        // adapting cleanly to snow/frost, night/twilight lighting, fog depth, wind, and moon reflection.
        bool moonReflection = !isDay && moonLit && !heavyCover && sky.ObscurationDensity < 0.70;
        int reflectionCol = moonReflection
            ? (int)Math.Round(Arc(tn).X, MidpointRounding.AwayFromZero)
            : (twilight && !heavyCover ? (int)Math.Round(Arc(td).X, MidpointRounding.AwayFromZero) : -1);
        DrawGround(
            grid, cols, hz, scene.Terrain,
            snowy: sky.IsSnowyGround || sky.Thermal == WeatherThermalState.Cold,
            cold: sky.IsSnowyGround || sky.Thermal == WeatherThermalState.Cold,
            isDay: isDay,
            twilight: twilight,
            fogDensity: sky.Obscuration != WeatherObscuration.None ? sky.ObscurationDensity : 0.0,
            windLevel: sky.WindLevel,
            reflectionCol: reflectionCol,
            moonReflection: moonReflection,
            tick: tick);
    }

    private static void DrawGround(
        Span<WeatherDotLayer> grid,
        int cols,
        int hz,
        in WeatherTerrainProfile terrain,
        bool snowy,
        bool cold,
        bool isDay,
        bool twilight,
        double fogDensity,
        double windLevel,
        int reflectionCol,
        bool moonReflection,
        int tick)
    {
        if (terrain.Kind == WeatherTerrainKind.Classic)
        {
            for (int x = 0; x < cols; x++)
            {
                int hill = Math.Max(0, (int)Math.Round(3.0 - Math.Abs(x - cols * 0.8) / 2.4, MidpointRounding.AwayFromZero))
                    + Math.Max(0, (int)Math.Round(1.6 - Math.Abs(x - cols * 0.12) / 2.2, MidpointRounding.AwayFromZero));
                int top = Math.Max(0, hz - hill);
                for (int y = top; y < hz; y++)
                    grid[y * cols + x] = (snowy && y == top && hill >= 1) ? WeatherDotLayer.Snow : WeatherDotLayer.Hill;
                grid[hz * cols + x] = WeatherDotLayer.Horizon;
            }
            return;
        }

        // Strict height discipline: terrain stays delicate along the bottom ~22-26% of the sky so clouds, precip, and warnings stay airy.
        int maxH = Math.Clamp((hz - 3) / 3, 2, cols > 30 ? 5 : 4);
        bool litNight = !isDay || twilight;
        bool heavyFog = fogDensity >= 0.70;
        int shift = (terrain.Seed % 5) - 2;

        static bool PreservesSky(WeatherDotLayer existing) => existing is
            WeatherDotLayer.Sun or WeatherDotLayer.Ray or WeatherDotLayer.Moon or WeatherDotLayer.MoonDark
            or WeatherDotLayer.Rain or WeatherDotLayer.Snow or WeatherDotLayer.Bolt;

        static void SetCell(Span<WeatherDotLayer> g, int c, int hzRow, int x, int y, WeatherDotLayer layer)
        {
            if ((uint)x >= (uint)c || (uint)y > (uint)hzRow) return;
            int idx = y * c + x;
            if (y < hzRow && PreservesSky(g[idx])) return;
            g[idx] = layer;
        }

        static void FillBackRidge(Span<WeatherDotLayer> g, int c, int hzRow, int x, int h)
        {
            if ((uint)x >= (uint)c || h <= 0) return;
            int top = Math.Max(0, hzRow - h);
            for (int y = top; y < hzRow; y++)
            {
                int idx = y * c + x;
                if (!PreservesSky(g[idx])) g[idx] = WeatherDotLayer.Horizon;
            }
        }

        static void FillForeColumn(Span<WeatherDotLayer> g, int c, int hzRow, int x, int h, bool snowCap, int snowRows = 1)
        {
            if ((uint)x >= (uint)c || h <= 0) return;
            int top = Math.Max(0, hzRow - h);
            for (int y = top; y < hzRow; y++)
            {
                int idx = y * c + x;
                if (PreservesSky(g[idx])) continue;
                bool isSnow = snowCap && (y - top) < snowRows && h >= 1;
                g[idx] = isSnow ? WeatherDotLayer.Snow : WeatherDotLayer.Hill;
            }
        }

        void DrawWaterSpan(Span<WeatherDotLayer> g, int x0, int x1)
        {
            int from = Math.Clamp(x0, 0, cols - 1);
            int to = Math.Clamp(x1, 0, cols - 1);
            int cadence = windLevel >= 0.45 ? 2 : 4;
            int phase = cold ? 0 : tick / cadence;
            for (int x = from; x <= to; x++)
            {
                WeatherDotLayer cell = WeatherDotLayer.Water;
                if (!cold && WrapInt(x + phase, 7) == 0)
                    cell = WeatherDotLayer.Horizon;
                else if (cold && WrapInt(x, 6) == 0)
                    cell = WeatherDotLayer.Snow;
                g[hz * cols + x] = cell;
            }
            if (!heavyFog && reflectionCol >= from && reflectionCol <= to)
            {
                int shimmerX = cold ? reflectionCol : Math.Clamp(reflectionCol + (WrapInt(tick / 3, 2) == 0 ? 0 : 1), from, to);
                g[hz * cols + shimmerX] = moonReflection ? WeatherDotLayer.Moon : WeatherDotLayer.Glow;
            }
        }

        // Optional real DEM contour modulation in [-0.5, +0.6] dots so cities with DEM data inherit their real surrounding relief.
        ulong ridgePacked = terrain.RidgePacked;
        double DemBoost(int x)
        {
            if (ridgePacked == 0) return 0.0;
            int sector = (int)Math.Floor((double)x / Math.Max(1, cols) * 16.0);
            int idx = ((sector % 16) + 16) % 16;
            int q = (int)((ridgePacked >> (idx * 3)) & 0x7UL);
            return (q / 7.0 - 0.45) * 1.1;
        }

        // Baseline horizon row before terrain-specific water overrides.
        for (int x = 0; x < cols; x++) grid[hz * cols + x] = WeatherDotLayer.Horizon;

        switch (terrain.Kind)
        {
            case WeatherTerrainKind.Alpine:
            {
                bool cap = snowy || terrain.PermanentSnowCap;
                double p1 = cols * 0.18 + shift * 0.4;
                double p2 = cols * 0.56 + shift * 0.5;
                double p3 = cols * 0.87 - shift * 0.3;
                double b1 = cols * 0.36;
                double b2 = cols * 0.72;
                for (int x = 0; x < cols; x++)
                {
                    if (!heavyFog)
                    {
                        double bh = Math.Max(0, (maxH - 1.4) - Math.Abs(x - b1) / 2.6)
                            + Math.Max(0, (maxH - 1.6) - Math.Abs(x - b2) / 2.4);
                        FillBackRidge(grid, cols, hz, x, Math.Clamp((int)Math.Round(bh, MidpointRounding.AwayFromZero), 0, Math.Max(1, maxH - 1)));
                    }
                    double d = DemBoost(x);
                    double h1 = Math.Max(0, (maxH - 1.0) - Math.Abs(x - p1) / 2.2);
                    double h2 = Math.Max(0, maxH - Math.Abs(x - p2) / 2.5);
                    double h3 = Math.Max(0, (maxH - 0.8) - Math.Abs(x - p3) / 2.1);
                    double best = Math.Max(h1, Math.Max(h2, h3));
                    int fh = best > 0.35 ? Math.Clamp((int)Math.Round(best + d * 0.6, MidpointRounding.AwayFromZero), 0, maxH) : 0;
                    int snowRows = (fh >= 4 && terrain.PermanentSnowCap) ? 2 : 1;
                    FillForeColumn(grid, cols, hz, x, fh, cap && fh >= 2, snowRows);
                }
                break;
            }

            case WeatherTerrainKind.KarstHills:
            {
                double k1 = cols * 0.14 + shift * 0.3;
                double k2 = cols * 0.33 + shift * 0.4;
                double k3 = cols * 0.74 - shift * 0.3;
                double k4 = cols * 0.90;
                double bk = cols * 0.53 + shift * 0.4;
                double reliefScale = terrain.ReliefLevel >= 2 ? 1.0 : 0.82;
                double peakMax = Math.Max(2.0, maxH * reliefScale);
                for (int x = 0; x < cols; x++)
                {
                    if (!heavyFog)
                    {
                        double bNorm = Math.Abs(x - bk) / Math.Max(3.0, cols * 0.16);
                        double bh = bNorm < 1.0 ? (peakMax - 1.1) * (1.0 - Math.Pow(bNorm, 1.5)) : 0;
                        FillBackRidge(grid, cols, hz, x, Math.Clamp((int)Math.Round(bh, MidpointRounding.AwayFromZero), 0, Math.Max(1, maxH - 1)));
                    }
                    static double KarstCone(double dist, double halfW, double amp)
                    {
                        double u = Math.Abs(dist) / Math.Max(2.0, halfW);
                        return u >= 1.0 ? 0.0 : amp * (1.0 - Math.Pow(u, 1.6));
                    }
                    double h1 = KarstCone(x - k1, cols * 0.12, peakMax * 0.78);
                    double h2 = KarstCone(x - k2, cols * 0.11, peakMax * 0.62);
                    double h3 = KarstCone(x - k3, cols * 0.15, peakMax);
                    double h4 = KarstCone(x - k4, cols * 0.10, peakMax * 0.70);
                    double best = Math.Max(Math.Max(h1, h2), Math.Max(h3, h4));
                    int fh = best > 0.35 ? Math.Clamp((int)Math.Round(best + DemBoost(x) * 0.45, MidpointRounding.AwayFromZero), 0, maxH) : 0;
                    FillForeColumn(grid, cols, hz, x, fh, snowy && fh >= 1);
                }
                if (terrain.HasWater)
                {
                    int w0 = (int)Math.Round(cols * 0.38);
                    int w1 = (int)Math.Round(cols * 0.62);
                    DrawWaterSpan(grid, w0, w1);
                }
                if (terrain.HasUrbanLights && litNight)
                {
                    int u1 = Math.Clamp((int)Math.Round(cols * 0.24), 2, cols - 3);
                    int u2 = Math.Clamp((int)Math.Round(cols * 0.68), 2, cols - 3);
                    int u3 = Math.Clamp((int)Math.Round(cols * 0.82), 2, cols - 3);
                    SetCell(grid, cols, hz, u1, hz - 1, WeatherDotLayer.AccentLit);
                    SetCell(grid, cols, hz, u2, hz - 1, WeatherDotLayer.AccentLit);
                    if (cols >= 28) SetCell(grid, cols, hz, u3, hz - 1, WeatherDotLayer.AccentLit);
                }
                break;
            }

            case WeatherTerrainKind.Coastal:
            {
                bool seaRight = terrain.WaterSide != 1;
                int capeEnd = (int)Math.Round(cols * 0.40);
                int capeH = Math.Clamp(maxH - 1, 2, 3);
                for (int i = 0; i <= capeEnd; i++)
                {
                    double t = (double)i / Math.Max(1, capeEnd);
                    double raw = (1.0 - Math.Pow(t, 1.55)) * capeH;
                    int h = Math.Clamp((int)Math.Round(raw, MidpointRounding.AwayFromZero), 0, capeH);
                    int x = seaRight ? i : (cols - 1 - i);
                    FillForeColumn(grid, cols, hz, x, h, snowy && h >= 1);
                }
                // Delicate miniature lighthouse standing cleanly above the cape tip against open sky & sea.
                int lhOffset = Math.Clamp(capeEnd - 2, 2, Math.Max(2, capeEnd - 1));
                int lhX = seaRight ? lhOffset : (cols - 1 - lhOffset);
                int lhH = Math.Min(maxH, Math.Clamp(maxH, 2, 4));
                int lhTopY = Math.Max(0, hz - lhH);
                for (int y = lhTopY + 1; y < hz; y++)
                    SetCell(grid, cols, hz, lhX, y, WeatherDotLayer.Hill);
                bool beaconOn = (litNight || fogDensity >= 0.45) && (WrapInt(tick, 6) < 4);
                SetCell(grid, cols, hz, lhX, lhTopY, beaconOn ? WeatherDotLayer.AccentLit : (snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill));

                // Open ocean horizon on the sea side.
                if (seaRight) DrawWaterSpan(grid, capeEnd, cols - 1);
                else DrawWaterSpan(grid, 0, cols - 1 - capeEnd);
                break;
            }

            case WeatherTerrainKind.LakeRiver:
            {
                int bankW = Math.Max(4, (int)Math.Round(cols * 0.25));
                int bankH = Math.Clamp(maxH - 1, 2, 3);
                if (!heavyFog)
                {
                    int mid = cols / 2 + shift;
                    for (int x = Math.Max(0, mid - 3); x <= Math.Min(cols - 1, mid + 3); x++)
                        if (Math.Abs(x - mid) <= 2)
                            FillBackRidge(grid, cols, hz, x, 1);
                }
                for (int i = 0; i < bankW; i++)
                {
                    double t = (double)i / Math.Max(1, bankW - 1);
                    int hL = Math.Clamp((int)Math.Round((1.0 - t * t) * bankH, MidpointRounding.AwayFromZero), 0, bankH);
                    int hR = Math.Clamp((int)Math.Round((1.0 - t * t) * Math.Max(1, bankH - 0.5), MidpointRounding.AwayFromZero), 0, bankH);
                    FillForeColumn(grid, cols, hz, i, hL, snowy && hL >= 1);
                    FillForeColumn(grid, cols, hz, cols - 1 - i, hR, snowy && hR >= 1);
                }
                DrawWaterSpan(grid, bankW - 1, cols - bankW);
                if (terrain.HasUrbanLights && litNight)
                {
                    SetCell(grid, cols, hz, Math.Clamp(bankW - 3, 1, cols - 2), hz - 1, WeatherDotLayer.AccentLit);
                    SetCell(grid, cols, hz, Math.Clamp(cols - bankW + 2, 1, cols - 2), hz - 1, WeatherDotLayer.AccentLit);
                }
                break;
            }

            case WeatherTerrainKind.Skyline:
            {
                // Minimalist stepped skyline: narrow separated towers with clean negative space, never a dense solid wall.
                ReadOnlySpan<(double Pos, int Width, double HFrac, bool Spire)> towers =
                [
                    (0.11, 2, 0.58, false),
                    (0.24, 3, 0.80, false),
                    (0.41, 2, 0.52, false),
                    (0.60, 3, 1.00, true),
                    (0.76, 2, 0.72, false),
                    (0.89, 2, 0.48, false),
                ];
                if (!heavyFog)
                {
                    ReadOnlySpan<(double Pos, int Width, int Height)> backBlocks =
                    [
                        (0.32, 2, Math.Max(1, maxH - 2)),
                        (0.50, 2, Math.Max(1, maxH - 2)),
                        (0.69, 2, Math.Max(1, maxH - 2)),
                    ];
                    foreach (var (pos, w, bh) in backBlocks)
                    {
                        int x0 = (int)Math.Round(pos * cols) + (shift / 2);
                        for (int dx = 0; dx < w; dx++) FillBackRidge(grid, cols, hz, x0 + dx, bh);
                    }
                }
                int litBudget = cols >= 28 ? 5 : 3;
                int litPlaced = 0;
                for (int i = 0; i < towers.Length; i++)
                {
                    var (pos, rawW, hFrac, spire) = towers[i];
                    int w = cols < 24 ? Math.Min(2, rawW) : rawW;
                    int h = Math.Clamp((int)Math.Round(maxH * hFrac, MidpointRounding.AwayFromZero), 2, maxH);
                    int cx = (int)Math.Round(pos * cols) + (((terrain.Seed >> (i % 4)) & 1) == 0 ? 0 : (i % 2 == 0 ? 1 : -1));
                    int x0 = Math.Clamp(cx - w / 2, 1, Math.Max(1, cols - w - 1));
                    int bodyH = spire && h >= 4 ? h - 1 : h;
                    for (int dx = 0; dx < w; dx++)
                        FillForeColumn(grid, cols, hz, x0 + dx, bodyH, snowy);
                    if (spire && h >= 4)
                        SetCell(grid, cols, hz, x0 + w / 2, hz - h, snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill);

                    if (litNight && terrain.HasUrbanLights && litPlaced < litBudget && bodyH >= 2)
                    {
                        int wx = x0 + ((i + terrain.Seed) % w);
                        int wy = hz - Math.Max(1, bodyH - 1);
                        SetCell(grid, cols, hz, wx, wy, WeatherDotLayer.AccentLit);
                        litPlaced++;
                        if (bodyH >= 4 && w >= 3 && litPlaced < litBudget)
                        {
                            int wx2 = x0 + (w - 1 - ((i + terrain.Seed) % w));
                            int wy2 = hz - 1;
                            if (wx2 != wx || wy2 != wy)
                            {
                                SetCell(grid, cols, hz, wx2, wy2, WeatherDotLayer.AccentLit);
                                litPlaced++;
                            }
                        }
                    }
                }
                if (terrain.HasWater) DrawWaterSpan(grid, 0, cols - 1);
                break;
            }

            case WeatherTerrainKind.Forest:
            {
                // Soft low slope punctuated by crisply separated miniature pixel conifers (snow dusts tips, keeping trunks grounded).
                for (int x = 0; x < cols; x++)
                {
                    double u = Math.Sin((x + shift) * Math.PI / Math.Max(10, cols));
                    if (u > 0.35) SetCell(grid, cols, hz, x, hz - 1, WeatherDotLayer.Hill);
                }
                ReadOnlySpan<(double Pos, int ExtraH)> pines =
                [
                    (0.11, 0),
                    (0.25, 1),
                    (0.43, 0),
                    (0.64, 1),
                    (0.79, 0),
                    (0.91, 1),
                ];
                int count = cols < 24 ? 4 : pines.Length;
                for (int i = 0; i < count; i++)
                {
                    int px = Math.Clamp((int)Math.Round(pines[i].Pos * cols), 1, cols - 2);
                    int th = Math.Min(maxH, Math.Clamp(3 + pines[i].ExtraH, 2, maxH));
                    SetCell(grid, cols, hz, px - 1, hz - 1, WeatherDotLayer.Hill);
                    SetCell(grid, cols, hz, px, hz - 1, WeatherDotLayer.Hill);
                    SetCell(grid, cols, hz, px + 1, hz - 1, WeatherDotLayer.Hill);
                    for (int y = hz - th + 1; y < hz - 1; y++)
                        SetCell(grid, cols, hz, px, y, WeatherDotLayer.Hill);
                    if (th >= 4)
                    {
                        WeatherDotLayer shoulder = snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill;
                        SetCell(grid, cols, hz, px - 1, hz - 2, shoulder);
                        SetCell(grid, cols, hz, px + 1, hz - 2, shoulder);
                    }
                    SetCell(grid, cols, hz, px, hz - th, snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill);
                }
                break;
            }

            case WeatherTerrainKind.Desert:
            {
                // Sweeping asymmetric barchan dunes (long windward rise, crisp leeward drop).
                double d1 = cols * 0.30 + shift * 0.5;
                double d2 = cols * 0.76 - shift * 0.4;
                double backCrest = cols * 0.54 + shift * 0.3;
                int duneH = Math.Clamp(maxH - 1, 2, 3);
                static double Dune(double x, double crest, double leftSpan, double rightSpan, double amp)
                {
                    double dx = x - crest;
                    if (dx <= 0)
                    {
                        double u = -dx / Math.Max(3.0, leftSpan);
                        return u >= 1.0 ? 0.0 : amp * Math.Pow(1.0 - u, 1.25);
                    }
                    else
                    {
                        double u = dx / Math.Max(1.8, rightSpan);
                        return u >= 1.0 ? 0.0 : amp * (1.0 - u);
                    }
                }
                for (int x = 0; x < cols; x++)
                {
                    if (!heavyFog)
                    {
                        double bh = Dune(x, backCrest, cols * 0.24, cols * 0.09, Math.Max(1.2, duneH - 0.8));
                        FillBackRidge(grid, cols, hz, x, Math.Clamp((int)Math.Round(bh, MidpointRounding.AwayFromZero), 0, Math.Max(1, duneH - 1)));
                    }
                    double h1 = Dune(x, d1, cols * 0.26, cols * 0.08, duneH * 0.85);
                    double h2 = Dune(x, d2, cols * 0.32, cols * 0.10, duneH);
                    int fh = Math.Clamp((int)Math.Round(Math.Max(h1, h2), MidpointRounding.AwayFromZero), 0, duneH);
                    FillForeColumn(grid, cols, hz, x, fh, snowy && fh >= 1);
                }
                break;
            }

            case WeatherTerrainKind.Volcanic:
            {
                // Iconic sweeping stratovolcano cone with a delicate flat caldera crest + optional snow cap & quiet lake/sea base.
                double cx = cols * 0.60 + shift * 0.4;
                double halfW = Math.Max(5.5, cols * 0.28);
                bool cap = snowy || terrain.PermanentSnowCap;
                for (int x = 0; x < cols; x++)
                {
                    if (!heavyFog)
                    {
                        double bh = Math.Max(0, 1.5 - Math.Abs(x - cols * 0.16) / 3.0);
                        FillBackRidge(grid, cols, hz, x, Math.Clamp((int)Math.Round(bh, MidpointRounding.AwayFromZero), 0, 2));
                    }
                    double d = Math.Abs(x - cx);
                    // Flat 2-3 dot caldera rim at apex + concave Fuji-like flanks.
                    double rim = cols >= 28 ? 1.2 : 0.8;
                    double h = d <= rim
                        ? maxH
                        : (d < halfW ? maxH * Math.Pow(1.0 - (d - rim) / Math.Max(2.0, halfW - rim), 1.45) : 0.0);
                    int fh = h > 0.35 ? Math.Clamp((int)Math.Round(h, MidpointRounding.AwayFromZero), 0, maxH) : 0;
                    int snowRows = fh >= 4 && cap ? 2 : 1;
                    FillForeColumn(grid, cols, hz, x, fh, cap && fh >= Math.Max(2, maxH - 1), snowRows);
                }
                if (terrain.HasWater) DrawWaterSpan(grid, 0, Math.Clamp((int)Math.Round(cols * 0.42), 4, cols - 1));
                break;
            }

            case WeatherTerrainKind.TropicalIsland:
            {
                // Low curving sandbar/atoll on one side + 2 airy separated leaning palms + wide calm tropical water horizon.
                bool seaRight = terrain.WaterSide != 1;
                int isleW = Math.Max(8, (int)Math.Round(cols * 0.38));
                for (int i = 0; i < isleW; i++)
                {
                    double t = (double)i / Math.Max(1, isleW - 1);
                    int h = t < 0.72 ? 1 : 0;
                    int x = seaRight ? i : (cols - 1 - i);
                    FillForeColumn(grid, cols, hz, x, h, snowy && h >= 1);
                }
                int palmH = Math.Min(maxH, Math.Clamp(maxH, 2, 4));
                int p1Off = Math.Clamp((int)Math.Round(cols * 0.11), 2, Math.Max(2, isleW - 5));
                int p2Off = Math.Clamp(p1Off + 6, p1Off + 4, Math.Max(p1Off + 4, isleW - 1));
                int lean = seaRight ? 1 : -1;
                void DrawPalm(Span<WeatherDotLayer> g, int baseX, int height, int dirLean)
                {
                    SetCell(g, cols, hz, baseX, hz - 1, WeatherDotLayer.Hill);
                    if (height >= 3) SetCell(g, cols, hz, baseX, hz - 2, WeatherDotLayer.Hill);
                    int crownX = baseX + dirLean;
                    int crownY = hz - height;
                    if (height >= 4) SetCell(g, cols, hz, crownX, hz - 3, WeatherDotLayer.Hill);
                    WeatherDotLayer frond = snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill;
                    SetCell(g, cols, hz, crownX, crownY, frond);
                    SetCell(g, cols, hz, crownX - 1, crownY, frond);
                    SetCell(g, cols, hz, crownX + 1, crownY, frond);
                    SetCell(g, cols, hz, crownX - 2, crownY + 1, frond);
                    SetCell(g, cols, hz, crownX + 2, crownY + 1, frond);
                }
                DrawPalm(grid, seaRight ? p1Off : (cols - 1 - p1Off), palmH, -lean);
                if (cols >= 26) DrawPalm(grid, seaRight ? p2Off : (cols - 1 - p2Off), Math.Max(2, palmH - 1), lean);

                if (seaRight) DrawWaterSpan(grid, Math.Max(2, isleW - 3), cols - 1);
                else DrawWaterSpan(grid, 0, Math.Min(cols - 3, cols - isleW + 2));
                break;
            }

            case WeatherTerrainKind.OldTown:
            {
                // Rhythmic stepped pitched eaves + one slender tiered pagoda/spire silhouette + sparse warm lantern lights at night.
                int pagodaX = Math.Clamp((int)Math.Round(cols * 0.72) + (shift / 2), 4, cols - 4);
                if (!heavyFog)
                {
                    for (int x = 2; x < cols - 2; x += 6)
                    {
                        FillBackRidge(grid, cols, hz, x, 1);
                        FillBackRidge(grid, cols, hz, x + 1, 1);
                    }
                }
                // Three low rhythmic gabled rooftops with breathing space between them.
                ReadOnlySpan<(double Pos, int HalfW, int Height)> roofs =
                [
                    (0.16, 2, 2),
                    (0.38, 2, Math.Min(3, maxH - 1)),
                    (0.88, 1, 2),
                ];
                foreach (var (pos, hw, rh) in roofs)
                {
                    int rx = Math.Clamp((int)Math.Round(pos * cols) + (shift / 2), hw + 1, cols - hw - 2);
                    for (int dx = -hw; dx <= hw; dx++)
                    {
                        int h = dx == 0 ? rh : Math.Max(1, rh - 1);
                        FillForeColumn(grid, cols, hz, rx + dx, h, snowy);
                    }
                    if (litNight && terrain.HasUrbanLights)
                        SetCell(grid, cols, hz, rx, hz - 1, WeatherDotLayer.AccentLit);
                }
                // Delicate stepped pagoda / historic bell spire.
                int ph = Math.Min(maxH, Math.Clamp(maxH, 2, 5));
                for (int dx = -2; dx <= 2; dx++) SetCell(grid, cols, hz, pagodaX + dx, hz - 1, WeatherDotLayer.Hill);
                for (int dx = -1; dx <= 1; dx++) SetCell(grid, cols, hz, pagodaX + dx, hz - 2, WeatherDotLayer.Hill);
                if (ph >= 4)
                {
                    for (int dx = -1; dx <= 1; dx++) SetCell(grid, cols, hz, pagodaX + dx, hz - 3, snowy && dx != 0 ? WeatherDotLayer.Snow : WeatherDotLayer.Hill);
                }
                for (int y = hz - ph; y < hz - 2; y++)
                    SetCell(grid, cols, hz, pagodaX, y, (snowy && y == hz - ph) ? WeatherDotLayer.Snow : WeatherDotLayer.Hill);
                if (litNight && terrain.HasUrbanLights)
                    SetCell(grid, cols, hz, pagodaX, hz - 2, WeatherDotLayer.AccentLit);

                if (terrain.HasWater) DrawWaterSpan(grid, 0, cols - 1);
                break;
            }

            case WeatherTerrainKind.CanyonMesa:
            {
                // Iconic flat-topped stepped mesa / Danxia tablelands with crisp vertical cliff drops and open canyon floor.
                int m1MaxStart = Math.Max(1, cols - 8);
                int m1Start = Math.Clamp((int)Math.Round(cols * 0.08) + (shift / 2), 1, m1MaxStart);
                int m1Len = Math.Clamp((int)Math.Round(cols * 0.22), Math.Min(4, Math.Max(2, cols / 4)), 8);
                int m1Base = Math.Min(maxH, Math.Clamp(maxH - 1, 2, 3));
                int m1H = ridgePacked != 0
                    ? Math.Clamp((int)Math.Round(m1Base + DemBoost(m1Start + m1Len / 2) * 1.4, MidpointRounding.AwayFromZero), 1, maxH)
                    : m1Base;
                int m2MaxStart = Math.Max(1, cols - 6);
                int m2MinStart = Math.Min(m1Start + m1Len + 2, m2MaxStart);
                int m2Start = Math.Clamp((int)Math.Round(cols * 0.62) - (shift / 2), m2MinStart, m2MaxStart);
                int m2Len = Math.Clamp((int)Math.Round(cols * 0.26), Math.Min(5, Math.Max(2, cols - m2Start - 1)), 10);
                int m2Base = Math.Min(maxH, Math.Clamp(maxH, 2, 4));
                int m2H = ridgePacked != 0
                    ? Math.Clamp((int)Math.Round(m2Base + DemBoost(m2Start + m2Len / 2) * 1.4, MidpointRounding.AwayFromZero), 1, maxH)
                    : m2Base;

                if (!heavyFog)
                {
                    int b0 = Math.Clamp(m1Start + m1Len + 1, 1, Math.Max(1, cols - 4));
                    int b1 = Math.Clamp(m2Start - 1, b0, Math.Max(b0, cols - 2));
                    for (int x = b0; x <= b1; x++)
                        if ((x - b0) >= 1 && (b1 - x) >= 1)
                        {
                            int bh = ridgePacked != 0
                                ? Math.Clamp((int)Math.Round(Math.Max(1, m1H - 1) + DemBoost(x), MidpointRounding.AwayFromZero), 1, maxH)
                                : Math.Max(1, m1H - 1);
                            FillBackRidge(grid, cols, hz, x, bh);
                        }
                }
                void DrawMesa(Span<WeatherDotLayer> g, int start, int len, int height)
                {
                    for (int i = 0; i < len; i++)
                    {
                        // Stepped talus foot on the two outer columns, crisp flat plateau across the top.
                        int h = (i == 0 || i == len - 1) ? Math.Max(1, height - 1) : height;
                        FillForeColumn(g, cols, hz, start + i, h, snowy && h >= 1);
                    }
                }
                DrawMesa(grid, m1Start, m1Len, m1H);
                DrawMesa(grid, m2Start, m2Len, m2H);
                break;
            }

            case WeatherTerrainKind.Savanna:
            {
                // Vast open horizon + 1 gentle distant kopje rise + 2 iconic flat-topped acacia silhouettes.
                double riseCenter = cols * 0.78 + shift * 0.4;
                for (int x = 0; x < cols; x++)
                {
                    double u = Math.Abs(x - riseCenter) / Math.Max(3.5, cols * 0.18);
                    int h = u < 1.0 ? Math.Clamp((int)Math.Round(1.4 * (1.0 - u * u), MidpointRounding.AwayFromZero), 0, 1) : 0;
                    if (!heavyFog && h > 0) FillBackRidge(grid, cols, hz, x, h);
                }
                void DrawAcacia(Span<WeatherDotLayer> g, int tx, int trunkH, int canopyHalfW)
                {
                    for (int y = hz - trunkH; y < hz; y++)
                        SetCell(g, cols, hz, tx, y, WeatherDotLayer.Hill);
                    int cy = hz - trunkH - 1;
                    WeatherDotLayer topLayer = snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill;
                    for (int dx = -canopyHalfW; dx <= canopyHalfW; dx++)
                        SetCell(g, cols, hz, tx + dx, cy, topLayer);
                }
                int a1 = Math.Clamp((int)Math.Round(cols * 0.24) + (shift / 2), 3, Math.Max(3, cols - 5));
                DrawAcacia(grid, a1, Math.Clamp(maxH - 1, 1, Math.Max(1, maxH - 1)), cols >= 26 ? 2 : 1);
                if (cols >= 24)
                {
                    int a2 = Math.Clamp((int)Math.Round(cols * 0.58) - (shift / 2), 4, Math.Max(4, cols - 4));
                    DrawAcacia(grid, a2, Math.Clamp(maxH - 2, 1, Math.Max(1, maxH - 1)), 1);
                }
                break;
            }

            case WeatherTerrainKind.PolarTundra:
            {
                // Tabular icebergs / glacier shelves resting on a frigid polar sea with crisp snow caps.
                DrawWaterSpan(grid, 0, cols - 1);
                int g1MaxStart = Math.Max(1, cols - 7);
                int g1Start = Math.Clamp((int)Math.Round(cols * 0.10), 1, g1MaxStart);
                int g1Len = Math.Clamp((int)Math.Round(cols * 0.20), Math.Min(4, Math.Max(2, cols / 4)), 7);
                int g2MaxStart = Math.Max(1, cols - 6);
                int g2MinStart = Math.Min(g1Start + g1Len + 3, g2MaxStart);
                int g2Start = Math.Clamp((int)Math.Round(cols * 0.64) + (shift / 2), g2MinStart, g2MaxStart);
                int g2Len = Math.Clamp((int)Math.Round(cols * 0.24), Math.Min(5, Math.Max(2, cols - g2Start - 1)), 9);
                int gH = Math.Min(maxH, Math.Clamp(maxH - 1, 2, 3));
                void DrawIceShelf(Span<WeatherDotLayer> g, int start, int len, int height)
                {
                    for (int i = 0; i < len; i++)
                    {
                        int h = (i == 0 || i == len - 1) ? 1 : height;
                        FillForeColumn(g, cols, hz, start + i, h, snowCap: true, snowRows: 1);
                    }
                }
                DrawIceShelf(grid, g1Start, g1Len, Math.Max(2, gH - 1));
                DrawIceShelf(grid, g2Start, g2Len, gH);
                // Delicate low floating ice floe dot on the water between shelves.
                int floeX = (g1Start + g1Len + g2Start) / 2;
                SetCell(grid, cols, hz, floeX, hz, WeatherDotLayer.Snow);
                if (cols >= 28) SetCell(grid, cols, hz, floeX + 1, hz, WeatherDotLayer.Snow);
                break;
            }

            case WeatherTerrainKind.Plain:
            default:
            {
                // Minimalist open plain: one quiet low swell + a tiny distant grove, airy and calm.
                double swellCenter = cols * 0.72 + shift * 0.5;
                for (int x = 0; x < cols; x++)
                {
                    double u = Math.Abs(x - swellCenter) / Math.Max(4.0, cols * 0.22);
                    int h = u < 1.0 ? Math.Clamp((int)Math.Round(1.8 * (1.0 - u * u), MidpointRounding.AwayFromZero), 0, 2) : 0;
                    FillForeColumn(grid, cols, hz, x, h, snowy && h >= 1);
                }
                // Delicate 2-dot micro grove on the opposite side for subtle scale.
                int gx = Math.Clamp((int)Math.Round(cols * 0.18) + (shift / 2), 2, cols - 4);
                SetCell(grid, cols, hz, gx, hz - 1, WeatherDotLayer.Hill);
                SetCell(grid, cols, hz, gx + 1, hz - 1, WeatherDotLayer.Hill);
                SetCell(grid, cols, hz, gx, hz - 2, snowy ? WeatherDotLayer.Snow : WeatherDotLayer.Hill);
                if (terrain.HasUrbanLights && litNight)
                {
                    SetCell(grid, cols, hz, Math.Clamp(gx + 3, 2, cols - 2), hz - 1, WeatherDotLayer.AccentLit);
                    if (cols >= 28) SetCell(grid, cols, hz, Math.Clamp((int)Math.Round(cols * 0.66), 2, cols - 2), hz - 1, WeatherDotLayer.AccentLit);
                }
                break;
            }
        }
    }

    // 7 x 7 mini dot-matrix weather glyphs (S sun, M moon, C cloud, D dark cloud, R rain, Z bolt, F fog, N snow, W wind).
    private static readonly Dictionary<string, string[]> MiniGlyphs = new()
    {
        ["sun"] = [
            "...S...",
            ".S...S.",
            "..SSS..",
            "S.SSS.S",
            "..SSS..",
            ".S...S.",
            "...S...",
        ],
        ["moon"] = [
            "..MMM..",
            ".MM....",
            "MM.....",
            "MM.....",
            "MM.....",
            ".MM....",
            "..MMM..",
        ],
        ["partly"] = [
            "S.S....",
            ".SSS...",
            "SSSCC..",
            ".SCCCC.",
            "CCCCCCC",
            ".CCCCC.",
            ".......",
        ],
        ["partlyNight"] = [
            "MM.....",
            "M......",
            "M..CC..",
            "MMCCCC.",
            "CCCCCCC",
            ".CCCCC.",
            ".......",
        ],
        ["cloud"] = [
            ".......",
            "..CC...",
            ".CCCCC.",
            "CCCCCCC",
            "CCCCCCC",
            ".CCCCC.",
            ".......",
        ],
        ["drizzle"] = [
            "..CC...",
            ".CCCCC.",
            "CCCCCCC",
            ".CCCCC.",
            ".......",
            ".R...R.",
            "...R...",
        ],
        ["rain"] = [
            "..DD...",
            ".DDDDD.",
            "DDDDDDD",
            ".DDDDD.",
            ".......",
            ".R.R.R.",
            "R.R.R..",
        ],
        ["storm"] = [
            "..DD...",
            ".DDDDD.",
            "DDDDDDD",
            "..Z...R",
            ".ZZ..R.",
            "..Z....",
            ".Z.....",
        ],
        ["snow"] = [
            "N..N..N",
            ".......",
            ".N..N..",
            ".......",
            "N..N..N",
            ".......",
            ".N..N..",
        ],
        ["sleet"] = [
            "..DD...",
            ".DDDDD.",
            "DDDDDDD",
            ".DDDDD.",
            ".......",
            ".N.R.N.",
            "R.N.R..",
        ],
        ["mist"] = [
            "FFFFF..",
            ".......",
            "..FFFFF",
            ".......",
            "FFFFF..",
            ".......",
            ".FFFFFF",
        ],
        ["haze"] = [
            "..SSS..",
            ".SSSSS.",
            "..SSS..",
            "FFFFFF.",
            ".......",
            ".FFFFFF",
            ".......",
        ],
        ["hazeNight"] = [
            "MM.....",
            "M......",
            "MM.....",
            "FFFFFF.",
            ".......",
            ".FFFFFF",
            ".......",
        ],
        ["dust"] = [
            "UUUUU..",
            "....W.U",
            "WWWWW..",
            ".U...U.",
            "UUUUUU.",
            "..W...U",
            "UUUU...",
        ],
        ["windy"] = [
            "WWWWW..",
            ".....W.",
            "WWWWW..",
            ".......",
            "WWWWWW.",
            "......W",
            "WWWW...",
        ],
        ["heat"] = [
            ".SSS...",
            "SSSSS..",
            ".SSS...",
            ".......",
            "S.S.S.S",
            ".S.S.S.",
            ".......",
        ],
        ["fewClouds"] = [
            ".S.S...",
            "SSSS...",
            ".SS.CC.",
            "...CCCC",
            "..CCCCC",
            ".......",
            ".......",
        ],
        ["fewCloudsNight"] = [
            ".MM....",
            "MM.....",
            ".MM.CC.",
            "...CCCC",
            "..CCCCC",
            ".......",
            ".......",
        ],
        ["freezingRain"] = [
            "..DD...",
            ".DDDDD.",
            "DDDDDDD",
            ".DDDDD.",
            ".R...R.",
            "R.N.R.N",
            "..R....",
        ],
        ["hail"] = [
            "..DD...",
            ".DDDDD.",
            "DDDDDDD",
            "..Z..N.",
            ".ZZ.R.N",
            "..Z.N..",
            ".N...R.",
        ],
        ["blizzard"] = [
            "WWWWW..",
            "N.N...W",
            ".WWWWW.",
            "N..N.N.",
            "WWWWWW.",
            ".N.N..N",
            "N...N..",
        ],
        ["rimeFog"] = [
            "FFNFF..",
            ".......",
            "..FFNFF",
            ".......",
            "FNFFF..",
            ".......",
            ".FFNFFF",
        ],
        ["cold"] = [
            "...N...",
            ".N.N.N.",
            "..NNN..",
            "NNNNNNN",
            "..NNN..",
            ".N.N.N.",
            "...N...",
        ],
        ["unknown"] = [
            "..CCC..",
            ".C...C.",
            "....CC.",
            "...C...",
            ".......",
            "...C...",
            ".......",
        ],
    };

    private static readonly Dictionary<string, WeatherDotLayer[]> BuiltGlyphs = BuildGlyphs();

    private static Dictionary<string, WeatherDotLayer[]> BuildGlyphs()
    {
        var map = new Dictionary<string, WeatherDotLayer[]>(StringComparer.Ordinal);
        foreach (var (key, rows) in MiniGlyphs)
        {
            var cells = new WeatherDotLayer[49];
            for (int y = 0; y < 7; y++)
            {
                var row = rows[y];
                for (int x = 0; x < 7; x++)
                {
                    cells[y * 7 + x] = row[x] switch
                    {
                        'S' => WeatherDotLayer.Sun,
                        'M' => WeatherDotLayer.Moon,
                        'C' => WeatherDotLayer.Cloud,
                        'D' => WeatherDotLayer.CloudDark,
                        'R' => WeatherDotLayer.Rain,
                        'Z' => WeatherDotLayer.Bolt,
                        'F' => WeatherDotLayer.Fog,
                        'N' => WeatherDotLayer.Snow,
                        'W' => WeatherDotLayer.Wind,
                        'U' => WeatherDotLayer.Dust,
                        _ => WeatherDotLayer.Off
                    };
                }
            }
            map[key] = cells;
        }
        return map;
    }

    public static ReadOnlySpan<WeatherDotLayer> GlyphGrid(WeatherPhenomenon p, bool isDay)
    {
        if (p.IsUnknown) return BuiltGlyphs["unknown"];
        if (p.HasThunder) return BuiltGlyphs[p.PrecipKind == WeatherPrecipKind.Hail ? "hail" : "storm"];
        if (p.HasPrecipitation)
        {
            return p.PrecipKind switch
            {
                WeatherPrecipKind.Hail => BuiltGlyphs["hail"],
                WeatherPrecipKind.FreezingRain => BuiltGlyphs["freezingRain"],
                WeatherPrecipKind.Sleet => BuiltGlyphs["sleet"],
                WeatherPrecipKind.Snow => BuiltGlyphs[p.WindLevel >= 0.75 && p.PrecipIntensity >= 0.85 ? "blizzard" : "snow"],
                _ => BuiltGlyphs[p.PrecipIntensity < 0.36 && !p.IsShower ? "drizzle" : "rain"]
            };
        }
        if (p.Obscuration != WeatherObscuration.None)
        {
            return p.Obscuration switch
            {
                WeatherObscuration.Dust => BuiltGlyphs["dust"],
                WeatherObscuration.Haze => BuiltGlyphs[isDay ? "haze" : "hazeNight"],
                WeatherObscuration.RimeFog => BuiltGlyphs["rimeFog"],
                _ => BuiltGlyphs["mist"]
            };
        }
        if (p.WindLevel >= 0.70) return BuiltGlyphs["windy"];
        if (p.CloudCover >= 0.78) return BuiltGlyphs["cloud"];
        if (p.CloudCover >= 0.38) return BuiltGlyphs[isDay ? "partly" : "partlyNight"];
        if (p.CloudCover >= 0.14) return BuiltGlyphs[isDay ? "fewClouds" : "fewCloudsNight"];
        if (p.Thermal == WeatherThermalState.Hot && isDay) return BuiltGlyphs["heat"];
        if (p.Thermal == WeatherThermalState.Cold) return BuiltGlyphs["cold"];
        return BuiltGlyphs[isDay ? "sun" : "moon"];
    }

    // Selects up to `count` evenly spaced hourly slots starting with "now" (step = 3h by default, matching bilibili-margin).
    public static WeatherDotHourSlot[] SelectHourlySlots(WeatherSnapshot snapshot, DateTimeOffset localNow, int count = 6, int stepHours = 3, string nowLabel = "现在")
    {
        count = Math.Clamp(count, 1, 12);
        stepHours = Math.Max(1, stepHours);
        var list = new List<WeatherDotHourSlot>(count);

        var currentPhen = WeatherPhenomenon.Resolve(snapshot);
        int? nowRainProb = null;
        if (snapshot.Hours.Length > 0)
        {
            var parsed = ParseHours(snapshot.Hours);
            int nowIndex = FindNearestHourIndex(parsed, localNow.DateTime);
            if (nowIndex >= 0) nowRainProb = parsed[nowIndex].Point.RainProb;

            list.Add(new WeatherDotHourSlot(nowLabel, null, currentPhen, snapshot.Temperature, nowRainProb, snapshot.WindKmh, snapshot.WeatherCode));

            if (parsed.Count > 0)
            {
                var startHour = new DateTime(localNow.Year, localNow.Month, localNow.Day, localNow.Hour, 0, 0);
                var used = new HashSet<int>();
                if (nowIndex >= 0) used.Add(nowIndex);

                for (int slot = 1; slot < count; slot++)
                {
                    var target = startHour.AddHours(slot * stepHours);
                    int best = -1;
                    double bestDiff = double.MaxValue;
                    for (int i = 0; i < parsed.Count; i++)
                    {
                        if (used.Contains(i)) continue;
                        double diff = Math.Abs((parsed[i].Time - target).TotalMinutes);
                        if (diff < bestDiff && diff <= 90)
                        {
                            bestDiff = diff;
                            best = i;
                        }
                    }
                    if (best < 0) continue;
                    used.Add(best);
                    var hp = parsed[best];
                    list.Add(new WeatherDotHourSlot(
                        hp.Time.ToString("HH", CultureInfo.InvariantCulture),
                        hp.Time,
                        WeatherPhenomenon.Resolve(hp.Point),
                        hp.Point.Temperature,
                        hp.Point.RainProb,
                        hp.Point.WindKmh,
                        hp.Point.Code));
                }
            }
        }
        else if (snapshot.Temperature.HasValue || snapshot.WeatherCode.HasValue)
        {
            list.Add(new WeatherDotHourSlot(nowLabel, null, currentPhen, snapshot.Temperature, null, snapshot.WindKmh, snapshot.WeatherCode));
        }

        return list.ToArray();
    }

    // Selects today + next forecast days and computes a shared temperature scale for the discrete range bars.
    public static WeatherDotDailyPlan SelectDailyRows(
        WeatherSnapshot snapshot,
        DateTimeOffset localNow,
        int maxDays = 3,
        string todayLabel = "今天",
        string tomorrowLabel = "明天",
        Func<DayOfWeek, string>? weekdayFormatter = null)
    {
        maxDays = Math.Clamp(maxDays, 1, 7);
        DateTime todayDate = localNow.Date;

        var rows = new List<WeatherDotDayRow>(maxDays);
        foreach (var day in snapshot.Days)
        {
            if (rows.Count >= maxDays) break;
            if (!DateTime.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            if (d.Date < todayDate) continue;
            if (day.LowC is not { } low || day.HighC is not { } high || !double.IsFinite(low) || !double.IsFinite(high))
                continue;
            double lo = Math.Min(low, high);
            double hi = Math.Max(low, high);
            int offset = (d.Date - todayDate).Days;
            string label = offset == 0
                ? todayLabel
                : offset == 1
                    ? tomorrowLabel
                    : weekdayFormatter?.Invoke(d.DayOfWeek) ?? DefaultChineseWeekday(d.DayOfWeek);
            rows.Add(new WeatherDotDayRow(day.Date, label, WeatherPhenomenon.Resolve(day, day: true), lo, hi, offset == 0, day.Code, day.RainProb, day.WindMaxKmh));
        }

        if (rows.Count == 0)
            return new WeatherDotDailyPlan([], 0, 1, 1);

        double minTemp = rows.Min(r => r.Low);
        double maxTemp = rows.Max(r => r.High);
        if (snapshot.Temperature is { } cur && double.IsFinite(cur))
        {
            minTemp = Math.Min(minTemp, cur);
            maxTemp = Math.Max(maxTemp, cur);
        }
        int scaleLow = (int)Math.Floor(minTemp);
        int scaleHigh = (int)Math.Ceiling(maxTemp);
        int span = Math.Max(1, scaleHigh - scaleLow);
        return new WeatherDotDailyPlan(rows.ToArray(), scaleLow, scaleHigh, span);
    }

    // Maps a full [scaleLow, scaleLow + span] range onto at most maxCells discrete bar segments without truncating wide spans.
    public static WeatherDotRangeCells PlanRangeBar(
        int scaleLow,
        int span,
        double dayLow,
        double dayHigh,
        double? currentTemp,
        int maxCells = 21)
    {
        int safeSpan = Math.Max(1, span);
        int limit = Math.Max(2, maxCells);
        int count = (int)Math.Min((long)safeSpan + 1, limit);
        int IndexOf(double temp)
        {
            if (!double.IsFinite(temp)) return 0;
            double scaled = (temp - scaleLow) / safeSpan * (count - 1);
            if (!double.IsFinite(scaled)) return temp > scaleLow ? count - 1 : 0;
            return Math.Clamp((int)Math.Round(scaled, MidpointRounding.AwayFromZero), 0, count - 1);
        }
        double safeLow = double.IsFinite(dayLow) ? dayLow : (double.IsFinite(dayHigh) ? dayHigh : scaleLow);
        double safeHigh = double.IsFinite(dayHigh) ? dayHigh : safeLow;
        int lo = IndexOf(Math.Min(safeLow, safeHigh));
        int hi = IndexOf(Math.Max(safeLow, safeHigh));
        if (hi < lo) hi = lo;
        int? now = currentTemp is { } c && double.IsFinite(c) ? IndexOf(c) : null;
        return new WeatherDotRangeCells(count, lo, hi, now);
    }

    private static List<(DateTime Time, HourPoint Point)> ParseHours(HourPoint[] hours)
    {
        var list = new List<(DateTime, HourPoint)>(hours.Length);
        foreach (var h in hours)
        {
            if (string.IsNullOrWhiteSpace(h.Time)) continue;
            if (DateTime.TryParseExact(h.Time, "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                || DateTime.TryParse(h.Time, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            {
                list.Add((dt, h));
            }
        }
        return list;
    }

    private static int FindNearestHourIndex(List<(DateTime Time, HourPoint Point)> parsed, DateTime localNow)
    {
        int best = -1;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < parsed.Count; i++)
        {
            double diff = Math.Abs((parsed[i].Time - localNow).TotalMinutes);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = i;
            }
        }
        return bestDiff <= 90 ? best : -1;
    }

    private static string DefaultChineseWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };

    private static int WrapInt(int v, int n) => ((v % n) + n) % n;
    private static double WrapDouble(double v, double n) => !double.IsFinite(v) || !double.IsFinite(n) || n <= 0 ? 0.0 : ((v % n) + n) % n;
}
