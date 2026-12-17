namespace BrimDeck.Core;

// Surface-fitted color roles for 7x7 mini weather glyphs rendered directly on the panel surface
// (hourly strip, daily rows, and compact notch/capsule badges), calibrated independently from the sky well
// against all PanelPalette.SurfaceStops so custom themes with contrasting input wells or surface gradients stay legible.
public sealed record WeatherDotGlyphColors(
    ThemeColor Off,
    ThemeColor Glow,
    ThemeColor Star,
    ThemeColor MoonDark,
    ThemeColor Moon,
    ThemeColor Sun,
    ThemeColor Ray,
    ThemeColor Heat,
    ThemeColor Bird,
    ThemeColor Snow,
    ThemeColor Rain,
    ThemeColor Bolt,
    ThemeColor Cloud,
    ThemeColor CloudDark,
    ThemeColor Fog,
    ThemeColor Wind,
    ThemeColor Hill,
    ThemeColor Horizon,
    ThemeColor Dust)
{
    public ThemeColor Water { get; init; }
    public ThemeColor AccentLit { get; init; }
}

// Theme-derived color roles for the dot-matrix weather style (sky canvas, 7x7 mini glyphs, and segmented range bars).
// Every role is computed from the active PanelPalette's semantic tokens (matching WeatherInks' conventions: caution for sun/bolt,
// accent for rain, accent+primary for snow, secondary/tertiary for clouds/mist/ground, and input/hairline/rim for the sky well),
// with sky layers verified against the sky well composited over all PanelPalette.SurfaceStops and glyph/bar layers verified
// directly against PanelPalette.SurfaceStops.
public sealed record WeatherDotThemeColors(
    bool IsLight,
    ThemeColor WellBg,
    ThemeColor WellRef,
    ThemeColor WellBorder,
    ThemeColor Off,
    ThemeColor Glow,
    ThemeColor Star,
    ThemeColor MoonDark,
    ThemeColor Moon,
    ThemeColor Sun,
    ThemeColor Ray,
    ThemeColor Heat,
    ThemeColor Bird,
    ThemeColor Snow,
    ThemeColor Rain,
    ThemeColor Bolt,
    ThemeColor Cloud,
    ThemeColor CloudDark,
    ThemeColor Fog,
    ThemeColor Wind,
    ThemeColor Hill,
    ThemeColor Horizon,
    ThemeColor Dust,
    WeatherDotGlyphColors Glyphs,
    ThemeColor BarOff,
    ThemeColor BarNow,
    ThemeColor BarSun,
    ThemeColor BarCloud,
    ThemeColor BarRain,
    ThemeColor BarSnow,
    ThemeColor BarDust,
    ThemeColor LiveLed,
    ThemeColor LiveHalo,
    ThemeColor StaleLed,
    ThemeColor StaleHalo,
    ThemeColor WarnBlueBg,
    ThemeColor WarnBlueBorder,
    ThemeColor WarnBlueInk,
    ThemeColor WarnYellowBg,
    ThemeColor WarnYellowBorder,
    ThemeColor WarnYellowInk,
    ThemeColor WarnOrangeBg,
    ThemeColor WarnOrangeBorder,
    ThemeColor WarnOrangeInk,
    ThemeColor WarnRedBg,
    ThemeColor WarnRedBorder,
    ThemeColor WarnRedInk)
{
    public ThemeColor Divider { get; init; }
    public ThemeColor TimeInk { get; init; }
    public ThemeColor SecondaryInk { get; init; }
    public ThemeColor Water { get; init; }
    public ThemeColor AccentLit { get; init; }

    private static readonly ThemeColor MoonIndigo = ThemeColor.Parse("#9B9DF4");
    private static readonly ThemeColor WarnBlueAnchor = ThemeColor.Parse("#4DA3FF");
    private static readonly ThemeColor WarnYellowAnchor = ThemeColor.Parse("#E5B54F");
    private static readonly ThemeColor WarnOrangeAnchor = ThemeColor.Parse("#ED8B49");
    private static readonly ThemeColor WarnRedAnchor = ThemeColor.Parse("#EC5E5E");

    public static WeatherDotThemeColors From(PanelPalette palette, double surfaceOpacity)
    {
        var effects = palette.Effects;
        ThemeColor rawSurface = palette["surface"];
        ThemeColor surface = rawSurface.Over(ThemeColor.Black);
        bool isLight = !palette.IsDark;
        bool isGlass = rawSurface.A < 255;
        double opacity = double.IsFinite(surfaceOpacity) ? Math.Clamp(surfaceOpacity, 0.0, 1.0) : 1.0;
        double translucent = isGlass ? 1.0 : Math.Clamp(1.0 - opacity, 0.0, 1.0);
        bool isPixel = effects.Pixel > 0;
        bool hasSurfaceGradient = effects.SurfaceGradient is { Count: > 1 };

        ThemeColor[] surfaceStops = palette.SurfaceStops.Count > 0 ? [.. palette.SurfaceStops] : [surface];

        ThemeColor input = palette["input"].Over(surface);
        ThemeColor primary = palette["textPrimary"].Over(surface);
        ThemeColor secondary = palette["textSecondary"].Over(surface);
        ThemeColor tertiary = palette["textTertiary"].Over(surface);
        ThemeColor accent = palette["accent"].Over(surface);
        ThemeColor caution = palette["caution"].Over(surface);
        ThemeColor success = palette["success"].Over(surface);
        ThemeColor hairline = palette["hairline"];
        ThemeColor rim = palette["rim"];

        ThemeColor wellBg;
        ThemeColor wellBorder;
        if (isGlass)
        {
            wellBg = isLight ? primary.WithAlpha(0x1E) : input.WithAlpha(0x94);
            wellBorder = hairline.A >= 0x24 ? hairline : primary.WithAlpha(isLight ? (byte)0x2A : (byte)0x2E);
        }
        else
        {
            ThemeColor baseWell = input;
            // Ensure the recessed sky well visibly separates even if a custom theme leaves input identical to surface.
            if (ThemeColor.Difference(baseWell, surface) < 0.025)
            {
                baseWell = isLight
                    ? ThemeColor.Mix(surface, primary, 0.055)
                    : (surface.Luminance < 0.01 ? ThemeColor.Mix(surface, primary, 0.06) : ThemeColor.Mix(surface, ThemeColor.Black, 0.28));
            }
            byte wellAlpha = hasSurfaceGradient
                ? (byte)Math.Round(0xCC - 18 * translucent)
                : translucent > 0.005
                    ? (byte)Math.Round(255 - 50 * translucent)
                    : (byte)255;
            wellBg = wellAlpha < 255 ? baseWell.WithAlpha(wellAlpha) : baseWell;
            ThemeColor wellOpaque = wellBg.Over(surface);
            wellBorder = isPixel
                ? rim
                : (hairline.A >= 0x16 ? hairline : ThemeColor.Mix(wellOpaque, tertiary, 0.30));
            if (translucent > 0.005)
            {
                byte minBorderAlpha = (byte)Math.Round(40 + 28 * translucent);
                if (wellBorder.A < minBorderAlpha)
                    wellBorder = ThemeColor.Mix(wellBorder.Over(surface), primary, 0.35).WithAlpha(minBorderAlpha);
            }
        }

        ThemeColor[] wellStops = [.. surfaceStops.Select(stop => wellBg.Over(stop)).Distinct()];
        ThemeColor wellRef = wellStops[0];
        bool wellIsLight = wellStops.Average(stop => stop.Luminance) >= 0.18;

        ThemeColor FitWell(ThemeColor c, double minContrast) => c.Over(wellRef).EnsureContrast(wellStops, minContrast);
        ThemeColor FitSurface(ThemeColor c, double minContrast) => c.Over(surface).EnsureContrast(surfaceStops, minContrast);

        // Sky canvas layers (drawn inside the recessed sky well against wellStops).
        ThemeColor offBase = wellIsLight == isLight ? secondary : FitWell(secondary, 3.0);
        ThemeColor off = offBase.WithAlpha(wellIsLight ? (byte)0x1E : (byte)0x1C);

        ThemeColor sun = FitWell(caution, 3.2);
        ThemeColor ray = FitWell(ThemeColor.Mix(sun, primary, 0.14), 3.2);
        ThemeColor bolt = FitWell(ThemeColor.Mix(caution, primary, 0.28), 4.5);
        ThemeColor glow = sun.WithAlpha(wellIsLight ? (byte)0x4A : (byte)0x5C);
        ThemeColor heat = sun.WithAlpha(wellIsLight ? (byte)0x5C : (byte)0x6C);

        ThemeColor rain = FitWell(accent, 3.2);
        ThemeColor skySnowBase = ThemeColor.Mix(accent, primary, wellIsLight ? 0.38 : 0.58);
        ThemeColor snow = FitWell(skySnowBase, 3.2);

        ThemeColor skyMoonBase = ThemeColor.Mix(MoonIndigo, primary, wellIsLight ? 0.30 : 0.48);
        ThemeColor moon = FitWell(skyMoonBase, 4.5);
        ThemeColor moonDark = moon.WithAlpha(wellIsLight ? (byte)0x44 : (byte)0x3E);
        ThemeColor star = FitWell(ThemeColor.Mix(primary, caution, 0.22), 3.2);

        ThemeColor cloudBase = wellIsLight ? ThemeColor.Mix(secondary, wellRef, 0.08) : ThemeColor.Mix(secondary, primary, 0.16);
        ThemeColor cloud = FitWell(cloudBase, 3.2);
        ThemeColor cloudDarkBase = wellIsLight ? ThemeColor.Mix(primary, secondary, 0.45) : ThemeColor.Mix(tertiary, wellRef, 0.24);
        ThemeColor cloudDark = FitWell(cloudDarkBase, 2.2);
        if (ThemeColor.Difference(cloud, cloudDark) < 0.05)
        {
            cloudDark = wellIsLight
                ? FitWell(ThemeColor.Mix(cloud, wellRef, 0.35), 2.0)
                : FitWell(ThemeColor.Mix(cloud, wellRef, 0.42), 2.0);
        }
        ThemeColor fog = cloud.WithAlpha(wellIsLight ? (byte)0x8C : (byte)0x92);
        ThemeColor wind = FitWell(ThemeColor.Mix(accent, secondary, 0.55), 2.8);

        ThemeColor hillBase = ThemeColor.Mix(tertiary, accent, 0.18);
        ThemeColor hill = FitWell(ThemeColor.Mix(hillBase, wellRef, wellIsLight ? 0.18 : 0.22), 2.4);
        ThemeColor horizon = FitWell(ThemeColor.Mix(hill, wellRef, 0.34), 1.65);
        ThemeColor bird = FitWell(ThemeColor.Mix(primary, secondary, 0.35), 3.5);
        ThemeColor dustBase = ThemeColor.Mix(caution, secondary, 0.35);
        ThemeColor dust = FitWell(dustBase, 3.0);
        // Calm terrain water (softer than rain drops, clearly separated from hill mass) & subtle warm night window / lighthouse pinpoint accent.
        ThemeColor waterBase = ThemeColor.Mix(accent, wellRef, wellIsLight ? 0.34 : 0.40);
        ThemeColor water = FitWell(waterBase, 2.2);
        if (ThemeColor.Difference(water, hill) < 0.04)
        {
            ReadOnlySpan<ThemeColor> candidates =
            [
                FitWell(ThemeColor.Mix(accent, wellRef, wellIsLight ? 0.20 : 0.24), 2.5),
                FitWell(ThemeColor.Mix(accent, primary, wellIsLight ? 0.18 : 0.35), 3.4),
                FitWell(ThemeColor.Mix(primary, wellRef, wellIsLight ? 0.22 : 0.30), 3.6),
                FitWell(ThemeColor.Mix(accent, wellRef, wellIsLight ? 0.48 : 0.54), 2.2),
                FitWell(primary, 4.0)
            ];
            ThemeColor best = water;
            double bestDiff = ThemeColor.Difference(water, hill);
            foreach (var cand in candidates)
            {
                if (ThemeColor.Contrast(cand, wellRef) < 2.2) continue;
                double diff = ThemeColor.Difference(cand, hill);
                if (diff >= 0.04) { best = cand; break; }
                if (diff > bestDiff) { best = cand; bestDiff = diff; }
            }
            water = best;
        }
        ThemeColor accentLitBase = ThemeColor.Mix(caution, primary, wellIsLight ? 0.16 : 0.32);
        ThemeColor accentLit = FitWell(accentLitBase, 3.4);

        // 7x7 mini glyph layers (drawn directly on the panel surface against surfaceStops; lifted on translucent panels
        // so icons never collapse into desktop wallpaper at high transparency).
        ThemeColor gOff = secondary.WithAlpha(isLight ? (byte)0x1E : (byte)0x1C);
        double gBrightMin = 3.2 + 1.0 * translucent;
        ThemeColor gSun = FitSurface(caution, gBrightMin);
        ThemeColor gRay = FitSurface(ThemeColor.Mix(gSun, primary, 0.14), gBrightMin);
        ThemeColor gBolt = FitSurface(ThemeColor.Mix(caution, primary, 0.28), 4.5);
        ThemeColor gGlow = gSun.WithAlpha(isLight ? (byte)0x4A : (byte)0x5C);
        ThemeColor gHeat = gSun.WithAlpha(isLight ? (byte)0x5C : (byte)0x6C);

        ThemeColor gRain = FitSurface(accent, gBrightMin);
        ThemeColor surfSnowBase = ThemeColor.Mix(accent, primary, isLight ? 0.38 : 0.58);
        ThemeColor gSnow = FitSurface(surfSnowBase, gBrightMin);

        ThemeColor surfMoonBase = ThemeColor.Mix(MoonIndigo, primary, isLight ? 0.30 : 0.48);
        ThemeColor gMoon = FitSurface(surfMoonBase, 4.5);
        ThemeColor gMoonDark = gMoon.WithAlpha(isLight ? (byte)0x44 : (byte)0x3E);
        ThemeColor gStar = FitSurface(ThemeColor.Mix(primary, caution, 0.22), gBrightMin);

        ThemeColor gCloudSeed = isLight ? ThemeColor.Mix(secondary, surface, 0.08 * (1 - translucent)) : ThemeColor.Mix(secondary, primary, 0.16);
        ThemeColor gCloudBase = translucent > 0.005 ? ThemeColor.Mix(gCloudSeed, primary, 0.48 * translucent) : gCloudSeed;
        ThemeColor gCloud = FitSurface(gCloudBase, 3.2 + 2.2 * translucent);
        ThemeColor gCloudDarkSeed = isLight
            ? ThemeColor.Mix(primary, secondary, 0.45)
            : ThemeColor.Mix(tertiary, surface, 0.24 * (1 - translucent));
        ThemeColor gCloudDarkBase = translucent > 0.005 ? ThemeColor.Mix(gCloudDarkSeed, secondary, 0.55 * translucent) : gCloudDarkSeed;
        ThemeColor gCloudDark = FitSurface(gCloudDarkBase, 2.2 + 1.8 * translucent);
        if (ThemeColor.Difference(gCloud, gCloudDark) < 0.05)
        {
            double sep = isLight ? 0.35 : 0.42;
            gCloudDark = FitSurface(ThemeColor.Mix(gCloud, surface, sep * (1 - 0.35 * translucent)), 2.0 + 1.4 * translucent);
        }
        byte gFogAlpha = (byte)Math.Round((isLight ? 0x8C : 0x92) + (isLight ? 64 : 70) * translucent);
        ThemeColor gFog = gCloud.WithAlpha(gFogAlpha);
        ThemeColor gWind = FitSurface(ThemeColor.Mix(accent, translucent > 0.005 ? primary : secondary, 0.55), 2.8 + 1.4 * translucent);
        ThemeColor gHillAnchor = translucent > 0.005 ? ThemeColor.Mix(surface, secondary, translucent) : surface;
        ThemeColor gHill = FitSurface(ThemeColor.Mix(hillBase, gHillAnchor, isLight ? 0.18 : 0.22), 2.4 + 1.3 * translucent);
        ThemeColor gHorizon = FitSurface(ThemeColor.Mix(gHill, gHillAnchor, 0.34), 1.65 + 1.35 * translucent);
        ThemeColor gBird = FitSurface(ThemeColor.Mix(primary, secondary, 0.35), 3.5 + 0.8 * translucent);
        ThemeColor gDust = FitSurface(dustBase, 3.0 + 1.2 * translucent);
        ThemeColor gWater = FitSurface(ThemeColor.Mix(accent, surface, isLight ? 0.32 : 0.38), 2.2 + 1.1 * translucent);
        ThemeColor gAccentLit = FitSurface(accentLitBase, 3.4 + 0.8 * translucent);

        var glyphs = new WeatherDotGlyphColors(
            Off: gOff,
            Glow: gGlow,
            Star: gStar,
            MoonDark: gMoonDark,
            Moon: gMoon,
            Sun: gSun,
            Ray: gRay,
            Heat: gHeat,
            Bird: gBird,
            Snow: gSnow,
            Rain: gRain,
            Bolt: gBolt,
            Cloud: gCloud,
            CloudDark: gCloudDark,
            Fog: gFog,
            Wind: gWind,
            Hill: gHill,
            Horizon: gHorizon,
            Dust: gDust)
        {
            Water = gWater,
            AccentLit = gAccentLit
        };

        ThemeColor barOff = translucent > 0.005
            ? primary.WithAlpha((byte)Math.Round((isLight ? 52 : 58) + 26 * translucent))
            : ThemeColor.Mix(surface, secondary, isLight ? 0.14 : 0.18);
        ThemeColor barNow = FitSurface(primary, 4.5);
        double barMin = 3.0 + 1.2 * translucent;
        ThemeColor barSun = FitSurface(caution, barMin);
        ThemeColor barRain = FitSurface(accent, barMin);
        ThemeColor barSnow = FitSurface(surfSnowBase, barMin);
        ThemeColor barCloudSeed = ThemeColor.Mix(secondary, accent, 0.22);
        ThemeColor barCloudBase = translucent > 0.005 ? ThemeColor.Mix(barCloudSeed, primary, 0.42 * translucent) : barCloudSeed;
        ThemeColor barCloud = FitSurface(barCloudBase, 2.8 + 2.0 * translucent);
        ThemeColor barDust = FitSurface(ThemeColor.Mix(caution, secondary, 0.45), barMin);

        ThemeColor divider = hairline;
        if (translucent > 0.005)
        {
            byte minDividerAlpha = (byte)Math.Round(36 + 34 * translucent);
            if (divider.A < minDividerAlpha)
                divider = primary.WithAlpha(minDividerAlpha);
        }
        ThemeColor secondaryInk = translucent > 0.005
            ? FitSurface(ThemeColor.Mix(secondary, primary, 0.55 * translucent), 4.5 + 1.5 * translucent)
            : secondary;
        ThemeColor timeInk = translucent > 0.005
            ? FitSurface(ThemeColor.Mix(tertiary, primary, 0.72 * translucent), 4.0 + 1.8 * translucent)
            : tertiary;

        ThemeColor liveLed = FitSurface(success, 3.0 + 0.8 * translucent);
        ThemeColor staleLed = FitSurface(caution, 3.0 + 0.8 * translucent);

        (ThemeColor Bg, ThemeColor Border, ThemeColor Ink) FitWarning(ThemeColor anchor)
        {
            ThemeColor tinted = ThemeColor.Mix(wellRef, anchor, wellIsLight ? 0.14 : 0.22);
            ThemeColor bg = tinted.WithAlpha(wellIsLight ? (byte)0xEC : (byte)0xE6);
            ThemeColor[] bgStops = [.. wellStops.Select(stop => bg.Over(stop)).Distinct()];
            ThemeColor border = anchor.Over(wellRef).EnsureContrast(wellStops, 2.8);
            ThemeColor ink = anchor.Over(bgStops[0]).EnsureContrast(bgStops, 4.5);
            return (bg, border, ink);
        }

        var wBlue = FitWarning(WarnBlueAnchor);
        var wYellow = FitWarning(WarnYellowAnchor);
        var wOrange = FitWarning(WarnOrangeAnchor);
        var wRed = FitWarning(WarnRedAnchor);

        return new WeatherDotThemeColors(
            IsLight: isLight,
            WellBg: wellBg,
            WellRef: wellRef,
            WellBorder: wellBorder,
            Off: off,
            Glow: glow,
            Star: star,
            MoonDark: moonDark,
            Moon: moon,
            Sun: sun,
            Ray: ray,
            Heat: heat,
            Bird: bird,
            Snow: snow,
            Rain: rain,
            Bolt: bolt,
            Cloud: cloud,
            CloudDark: cloudDark,
            Fog: fog,
            Wind: wind,
            Hill: hill,
            Horizon: horizon,
            Dust: dust,
            Glyphs: glyphs,
            BarOff: barOff,
            BarNow: barNow,
            BarSun: barSun,
            BarCloud: barCloud,
            BarRain: barRain,
            BarSnow: barSnow,
            BarDust: barDust,
            LiveLed: liveLed,
            LiveHalo: liveLed.WithAlpha(0x38),
            StaleLed: staleLed,
            StaleHalo: staleLed.WithAlpha(0x38),
            WarnBlueBg: wBlue.Bg,
            WarnBlueBorder: wBlue.Border,
            WarnBlueInk: wBlue.Ink,
            WarnYellowBg: wYellow.Bg,
            WarnYellowBorder: wYellow.Border,
            WarnYellowInk: wYellow.Ink,
            WarnOrangeBg: wOrange.Bg,
            WarnOrangeBorder: wOrange.Border,
            WarnOrangeInk: wOrange.Ink,
            WarnRedBg: wRed.Bg,
            WarnRedBorder: wRed.Border,
            WarnRedInk: wRed.Ink)
        {
            Divider = divider,
            TimeInk = timeInk,
            SecondaryInk = secondaryInk,
            Water = water,
            AccentLit = accentLit
        };
    }
}
